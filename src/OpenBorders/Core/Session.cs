using System.Text;
using OpenBorders.Input;
using OpenBorders.Net;
using OpenBorders.Protocol;

namespace OpenBorders.Core;

/// <summary>
/// The brain: wires input capture (hooks) to the mesh (network) to injection,
/// and owns the focus-handoff state machine.
///
/// State model (see docs/ARCHITECTURE.md for the full picture):
///   _controlledBy  0        = this machine is FREE: local input is native,
///                             edge detection is armed, grants can be sent.
///                  X (id)   = this machine is DRIVEN by X: local input is
///                             suppressed and forwarded to X; X's packets are
///                             injected here.
///   _allMode       ALL-mode is a separate global state (OwnerAll broadcast);
///                     the host broadcasts native input, peers inject it.
///   Handoff flow   A (free) sends FocusGrant(B, landing) -> B injects its
///                 cursor at the landing spot, replies FocusAck, broadcasts
///                 OwnerTook(B) -> A sets _controlledBy=B and parks its
///                 (hidden) cursor. From then on A's physical input drives B.
///   Chain flow     B (free, cursor being injected by A) reaches B's own edge:
///                 B sends FocusGrant(C) + Yield(A stays routed via OwnerTook);
///                 C acks -> A re-targets _controlledBy=C (OwnerTook), B parks.
///   Take-back      Win+L / hotkeys on a driven machine are purely local:
///                 drop _controlledBy, unpark, re-inject the key. Yield tells
///                 the old target to park its now-stale cursor.
///   Override       A driven machine's PHYSICAL mouse always wins: moves pass
///                 through the hook (the hidden parked cursor tracks the
///                 mouse), pushing it to a desktop edge reclaims focus, and a
///                 driver silent for >10 s is reclaimed by a watchdog. Link
///                 loss and Bye packets reclaim too; buttons left down by a
///                 departing injector are released on disconnect.
///
/// Threading: hooks fire on the UI thread; packets arrive on mesh receive
/// threads. All state mutations go through _stateLock; injection itself is
/// lock-protected inside Injector.
/// </summary>
public sealed class Session : IInputSink
{
    private readonly AppConfig _cfg;
    private readonly object _stateLock = new();

    private Mesh? _mesh;
    private ClipboardSync? _clipboard;
    private bool _clipboardPolling = true;

    /// <summary>Enable/disable the clipboard poll loop (self-test turns it
    /// off so synthetic pushes aren't overwritten by real-clipboard reads).
    /// Safe to call before or after Start().</summary>
    public void SetClipboardPolling(bool on)
    {
        _clipboardPolling = on;
        if (_clipboard != null) _clipboard.PollingEnabled = on;
    }

    // ---- focus state ----
    private uint _controlledBy;            // 0 = free; else machine id driving me
    private uint _pendingGrantTarget;      // awaiting FocusAck from this id
    private long _lastHandoffMs;           // global handoff debounce
    private bool _allMode;
    private uint _allHost;                 // machine id hosting ALL mode
    private bool _cursorParked;
    private bool _relayParking;            // set when a chaining grant is in flight

    // ---- input-override safety (2026-12-31) ----
    private readonly Dictionary<uint, long> _lastPeerRx = new(); // peer id -> last packet tick
    private System.Threading.Timer? _staleTimer;               // driver-silence watchdog
    private System.Threading.Timer? _parkEnforceTimer;         // v2.6.22: keep the parked cursor hidden
    private uint _lastInputPeer;              // peer whose input we inject (stuck-button cleanup)

    // ---- focus lock (v2.1): grid-wide input pin ----
    private uint _lockTarget;              // 0 = unlocked; else machine id owning ALL input
    private uint _lockIssuer;              // who set the current lock (0 = local/cleared)

    // ---- multi-monitor topology (v2) ----
    private List<MonitorRect> _myMonitors = new();                 // my layout, wire order
    private readonly Dictionary<uint, List<MonitorRect>> _peerTopology = new(); // peer id -> their published layout
    private ScreenServer? _screenServer; // virtual-screens sideband (grid port + 102)
    private AgentServer? _agentServer; // agent-mode control endpoint (Setup "Agent mode" toggle)
    private BrainServer? _brainServer; // brain mode (freefall variant): grid orchestrator (Setup "Brain" card)

    // ---- brain mode (v2.4): peer agent credentials shared over the mesh ----
    internal sealed record PeerCred(string Name, string Ip, int Port, string Token);
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<uint, PeerCred> _peerCreds = new();

    // ---- v2.6 swarm roster (unified grid; master = the brain machine) ----
    private List<SwarmMember> _swarmRoster = new();
    private uint _swarmMasterId;
    private DateTime _lastRosterBroadcast = DateTime.MinValue;
    private int _swarmRosterGen;   // bumped when a peer adopts a new roster (UI refresh)
    private readonly Dictionary<uint, bool> _peerSyncReports = new(); // master-side: id -> honors layout sync
    /// <summary>Latest roster received (peers). BrainServer merges it into
    /// `machines` so the brain lists the WHOLE swarm, not just cred-sharing peers.</summary>
    internal IReadOnlyList<SwarmMember> SwarmRoster { get { lock (_stateLock) return _swarmRoster.ToList(); } }
    internal uint SwarmMasterId { get { lock (_stateLock) return _swarmMasterId; } }
    internal int SwarmRosterGen => _swarmRosterGen;
    internal bool IsSwarmMaster => _cfg.BrainModeEnabled;

    /// <summary>The sideband server — null until Start(). TrayApp hooks its
    /// StatusMessage for file-drop tray balloons.</summary>
    public ScreenServer? ScreenServer => _screenServer;
    public AgentServer? Agent => _agentServer;
    public BrainServer? Brain => _brainServer;

    // ---- movement tracking ----
    private int _lastForwardX = -1, _lastForwardY = -1;   // driven-mode delta base
    private int _lastLocalX = -1, _lastLocalY = -1;       // free-mode move tracking
    private NeighborSide _suppressSide = (NeighborSide)(-1); // hysteresis after landing
    private int _suppressAnchorX, _suppressAnchorY;
    // v2.6.2 post-handoff reclaim guard: the push that carries focus to a
    // neighbor continues into the parked cursor and reaches MY edge in the
    // same direction; reclaiming there snaps focus straight back (oscillation).
    private NeighborSide _reclaimGuardSide = (NeighborSide)(-1);
    private long _reclaimGuardUntil; // UTC ms

    // v2.6.10: post-landing grant-back window (the bounce fix). After I take
    // focus via a grant, I refuse to hand focus straight back to that same
    // machine for 2s (flat — v2.6.11 removed the distance escape that
    // boundary oscillation kept tripping).
    private uint _grantBackSourceId;
    private long _grantBackUntil;
    private int _grantBackAnchorX = -1, _grantBackAnchorY = -1;

    // v2.6.4 (P1 loop fix): the machine that last granted focus to me and the
    // moment I took it. The void-edge fallback must not bounce focus back to
    // that machine inside a 5s window, and the chain path must not fire within
    // 1.2s of a landing — together these end the grant/chain feedback loop
    // that flipped focus every ~300ms and mirrored input across the swarm.
    private uint _focusSourceId;
    private long _tookFocusMs; // UTC ms

    // v2.6.5 kill switch: input control (forward/inject/handoff) for THIS
    // machine, on/off. Off = input-neutral: local input stays 100% native
    // (FocusMode reports Owner so the hooks pass everything through),
    // incoming input packets are dropped, grants/handoffs are refused —
    // while mesh, agent, brain, screens and clipboard stay fully alive for
    // debugging. Toggle from the tray menu or remotely via the agent method
    // set_input_control. The app NEVER has to be closed to neutralize a
    // misbehaving machine again.
    private bool _inputControlEnabled = true;

    /// <summary>v2.6.5: true = this machine participates in input sharing.</summary>
    public bool InputControlEnabled => _inputControlEnabled;

    /// <summary>v2.6.5 kill switch — tray toggle + remote set_input_control.
    /// Disabling releases injected state and unparks the cursor (a debug
    /// machine must always show its own cursor); re-enabling clears the
    /// stale driven relationship (its input was dropped the whole window)
    /// and comes back native — edge handoffs rejoin the swarm naturally.</summary>
    public void SetInputControlEnabled(bool enabled)
    {
        lock (_stateLock)
        {
            if (_inputControlEnabled == enabled) return;
            _inputControlEnabled = enabled;
            if (enabled)
            {
                if (_controlledBy != 0)
                {
                    _controlledBy = 0;
                    Log("cleared stale driven state on re-enable (back to native)");
                }
            }
            else
            {
                Injector.ReleaseAll();  // clear any stuck injected buttons
                UnparkCursorLocked();   // cursor must be visible on a debug machine
            }
            Log($"input control {(enabled ? "ENABLED" : "DISABLED (debug kill switch)")}");
            StatusChanged?.Invoke();
        }
        _cfg.InputControlEnabled = enabled;
        try { _cfg.Save(); } catch { /* best effort */ }
    }

    public event Action? StatusChanged;
    public event Action? SettingsToggleRequested;
    public event Action? QuitRequested;
    /// <summary>Self-test hook: fired after every injected mouse event.</summary>
    public event Action<MouseEvents, int, int>? InjectedMouse;

    public Session(AppConfig cfg)
    {
        _cfg = cfg;
    }

    public uint MyMachineId => _cfg.MachineId;

    // ------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------

    /// <summary>Must be called on the UI thread (hook installation requires
    /// the thread's message pump). Pass installInputHooks:false for headless
    /// scenarios (self-test) where no global hooks should be grabbed.</summary>
    public void Start(bool installInputHooks = true)
    {
        // v2.6.26: defensive cursor restore on startup. SetSystemCursor blanking
        // is session-wide and process-independent: if a previous session was
        // killed while parked, EVERY cursor stays blanked until something
        // restores it. Restore on launch so the user ALWAYS has a cursor.
        // Idempotent + safe when not blanked; also drives the ShowCursor counter
        // firmly positive (the park loop can leave it at/below zero).
        try { Native.RestoreSystemCursors(); for (int i = 0; i < 64 && Native.ShowCursor(true) <= 0; i++) { } } catch { }
        _inputControlEnabled = _cfg.InputControlEnabled; // v2.6.5: kill-switch state survives restarts
        _myMonitors = MonitorTopology.GetLocalMonitors();
        _mesh = new Mesh(_cfg);
        _mesh.PacketReceived += OnPacket;
        _mesh.NeighborChanged += OnNeighborChanged;
        _mesh.StatusChanged += () => StatusChanged?.Invoke();
        _mesh.Start();

        // Driver-silence watchdog: reclaims focus if the machine driving me
        // stops sending anything (heartbeats are 2 s apart; 10 s = 5 misses).
        _staleTimer = new System.Threading.Timer(_ => CheckStaleDriver(), null,
            TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(1));

        // v2.6.22 park enforcement: while this machine is DRIVEN its cursor is
        // parked (hidden, centered). The ShowCursor counter is shared system-wide,
        // so any app calling ShowCursor(true) can reveal the parked cursor — it
        // then tracks the physical hand and "mirrors" the originator across two
        // screens. Re-assert the hide on a short cadence; it is drift-free and
        // no-ops whenever the cursor is legitimately visible (not parked).
        _parkEnforceTimer = new System.Threading.Timer(_ => EnforceCursorParked(), null,
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));

        _clipboard = new ClipboardSync(_cfg, this) { PollingEnabled = _clipboardPolling };

        // Virtual screens sideband (grid port + 102): view-only streaming of
        // this machine's monitors to key-holding peers. Separate socket on
        // purpose — video must never share the mesh link with input traffic.
        _screenServer = new ScreenServer(_cfg);
        _screenServer.FileDropDirectory = string.IsNullOrWhiteSpace(_cfg.FileDropDir) ? null : _cfg.FileDropDir.Trim();
        _screenServer.StatusMessage += msg => Log(msg);
        _screenServer.CadRequested += HandleCadRequest;
        _screenServer.SecureDesktopChanged += _ => StatusChanged?.Invoke();
        try { _screenServer.Start(); }
        catch (Exception ex) { Log($"screen server failed to start: {ex.Message}"); }

        // Agent mode (debug): token-authenticated TCP control endpoint so an
        // AI agent / obctl can operate this machine. Config saves tear the
        // session down and rebuild it (TrayApp), so the Setup toggle takes
        // effect here with no extra wiring.
        if (_cfg.AgentModeEnabled)
        {
            _agentServer = new AgentServer(_cfg);
            _agentServer.Session = this; // v2.6.5: set_input_control reaches the live session
            _agentServer.StatusMessage += msg => Log(msg);
            try { _agentServer.Start(); }
            catch (Exception ex) { Log($"agent server failed to start: {ex.Message}"); _agentServer = null; }
        }

        // Static peer agent credentials (v2.5.1): operator-seeded routing
        // entries so the brain can reach peers without their cooperation.
        // Injected before the brain starts so the first machines/act call
        // already sees them; mesh-shared creds overwrite on link-up; static
        // entries survive link loss (the agent endpoint != the mesh link).
        foreach (uint sid in InjectStaticPeers(_cfg, _peerCreds))
            Log($"static peer credential seeded: machine {sid} (brain can route to it)");

        // Brain mode (freefall variant): the grid orchestrator. Same lifecycle
        // as the agent endpoint; fails closed on an empty token (Start refuses).
        // Config saves tear the session down and rebuild it, and every re-link
        // re-sends AgentCred shares, so peers appear in the brain automatically.
        if (_cfg.BrainModeEnabled)
        {
            _brainServer = new BrainServer(_cfg, this);
            _brainServer.StatusMessage += msg => Log(msg);
            try { _brainServer.Start(); }
            catch (Exception ex) { Log($"brain server failed to start: {ex.Message}"); _brainServer = null; }
        }

        if (installInputHooks)
            InputHooks.Install(this);

        if (_cfg.ShareClipboard)
            _clipboard.Start();

        Log($"session started: version={BuildInfo.Version} id={_cfg.MachineId} name={_cfg.MachineName} port={_cfg.Port} hooks={installInputHooks} monitors={_myMonitors.Count}");
    }

    public void Stop()
    {
        try { _staleTimer?.Dispose(); } catch { }
        _staleTimer = null;
        try { _parkEnforceTimer?.Dispose(); } catch { }
        _parkEnforceTimer = null;
        // v2.6.26: ALWAYS restore cursors on exit (idempotent + safe). The old
        // `if (_cursorParked)` guard could miss a desync — flag false while the
        // cursors are actually blanked — stranding the user cursorless on exit.
        try { Native.RestoreSystemCursors(); for (int i = 0; i < 64 && Native.ShowCursor(true) <= 0; i++) { } } catch { }
        try { _clipboard?.Stop(); } catch { }
        try { InputHooks.Uninstall(); } catch { }
        try
        {
            // Tell peers we're going away so they regain focus cleanly.
            _mesh?.SendToAll(Packet.Create(PacketType.Bye, _cfg.MachineId, MachineIds.All));
        }
        catch { }
        try { _mesh?.Dispose(); } catch { }
        try { _screenServer?.Dispose(); } catch { }
        _screenServer = null;
        try { _agentServer?.Dispose(); } catch { }
        _agentServer = null;
        try { _brainServer?.Dispose(); } catch { }
        _brainServer = null;
        _peerCreds.Clear();
    }

    /// <summary>A viewer asked this machine to raise Ctrl+Alt+Del. SendSAS is
    /// only honored from a service process — hand off to the optional
    /// OpenBorders.Sas helper (Setup → Secure desktop installs it).</summary>
    void HandleCadRequest()
    {
        Log("CAD requested by viewer — asking the SAS helper service");
        string resp = SasClient.SendCommand("CAD");
        Log("SAS helper reply: " + resp);
    }

    // ------------------------------------------------------------------
    // IInputSink — called from the hooks (UI thread)
    // ------------------------------------------------------------------

    public FocusMode FocusMode
    {
        get
        {
            // v2.6.5 kill switch: report Owner so the hooks pass ALL local
            // input through natively (no suppression, no forwarding, no edge
            // detection) while this machine is input-neutral.
            if (!_inputControlEnabled) return FocusMode.Owner;
            lock (_stateLock)
            {
                // ALL mode is uniform (MWB semantics): every machine keeps its
                // input local AND broadcasts copies to all peers. AllHost/AllPeer
                // used to differ (peers were suppressed); that locked peers out
                // entirely, so ALL mode now always reports AllHost behavior.
                // _allHost is kept only to show WHO started the ALL-mode session.
                if (_allMode)
                    return FocusMode.AllHost;
                return _controlledBy != 0 ? FocusMode.Driven : FocusMode.Owner;
            }
        }
    }

    /// <summary>True while ALL mode (Ctrl×4) is active on this machine.
    /// Public observable for the self-test and tray status.</summary>
    public bool IsAllMode { get { lock (_stateLock) return _allMode; } }

    /// <summary>Machine id that started the current ALL-mode session
    /// (0 when ALL mode is off).</summary>
    public uint AllHostId { get { lock (_stateLock) return _allHost; } }

    public void OnLocalMouseMove(int x, int y)
    {
        lock (_stateLock)
        {
            if (_allMode) { _lastLocalX = x; _lastLocalY = y; return; } // edge switching disabled in ALL mode
            if (_controlledBy != 0) return; // driven: no edge detection here

            // Hysteresis: after a landing/handoff, don't re-trigger the same
            // side until the cursor has moved 64px back inside.
            if (_suppressSide != (NeighborSide)(-1))
            {
                int dx = Math.Abs(x - _suppressAnchorX);
                int dy = Math.Abs(y - _suppressAnchorY);
                if (dx > 64 || dy > 64)
                    _suppressSide = (NeighborSide)(-1);
            }

            TryEdgeHandoff(x, y, _lastLocalX, _lastLocalY);
            _lastLocalX = x;
            _lastLocalY = y;
        }
    }

    public void OnMouseEventForward(MouseEvents ev, int wheelData, int cursorX, int cursorY)
    {
        uint target;
        lock (_stateLock)
        {
            if (_allMode)
            {
                // MWB semantics (SwitchToMultipleMode → DesMachineID = ID.ALL):
                // in ALL mode EVERYONE's input is broadcast to EVERYONE and
                // stays natively local. No host gating, no suppression.
                target = MachineIds.All;
            }
            else
            {
                if (_controlledBy == 0) return; // free machine: input stays local
                target = _controlledBy;
            }

            if (ev == MouseEvents.Move)
            {
                // Relative deltas keep the remote cursor 1:1 with the physical
                // mouse regardless of resolution differences. The delta base is
                // re-seeded whenever focus changes (see ParkCursor/Unpark).
                if (_lastForwardX < 0) { _lastForwardX = cursorX; _lastForwardY = cursorY; }
                int dx = cursorX - _lastForwardX;
                int dy = cursorY - _lastForwardY;
                _lastForwardX = cursorX;
                _lastForwardY = cursorY;
                if (dx == 0 && dy == 0) return;
                SendMouse(target, (int)(MouseEvents.Move | MouseEvents.Relative), 0, dx, dy);
                return;
            }
        }
        SendMouse(target, (int)ev, wheelData, 0, 0);
    }

    /// <summary>Physical-mouse override: called from the mouse hook for every
    /// local move while DRIVEN (moves pass through the hook, so the hidden
    /// parked cursor tracks the physical mouse). When the local user pushes
    /// the cursor to a desktop edge, focus is reclaimed — the main system
    /// mouse ALWAYS overrides remote/virtual control. Returns true when the
    /// move reclaimed focus.</summary>
    public bool OnDrivenMouseMove(int x, int y)
    {
        lock (_stateLock)
        {
            if (_controlledBy == 0 || _allMode) return false;
            Native.RECT d = Native.GetVirtualDesktopBounds();
            // Phantom-position guard: a real cursor can never sit outside the
            // desktop rect. Out-of-range coords here are drifted parked-cursor /
            // forwarded-delta tracking samples, not a genuine edge push --
            // reclaiming on them bounced focus straight back a half-second after
            // every handoff (the dead-space / bounce-back-to-center bug). Only an
            // in-bounds edge position may reclaim.
            // v2.6.17b: the rect is EXCLUSIVE on right/bottom (rightmost pixel =
            // d.right-1, cf. SelfTestTriggerHandoff / ArmHysteresisForLanding),
            // so the first guard used x > d.right and let boundary artifacts at
            // exactly (d.right, y) / (x, d.bottom) -- observed live as (1920,258)
            // and (1348,1080) -- through. They reclaimed ~4 s after every
            // handoff, stole focus back, and unpark showed the idle parked
            // cursor at desktop center ("jump to center"). Reject >= instead:
            // the inclusive truth is left..right-1, top..bottom-1.
            if (x < d.left || x >= d.right || y < d.top || y >= d.bottom) return false;
            bool atEdge = x <= d.left + 1 || x >= d.right - 1 || y <= d.top + 1 || y >= d.bottom - 1;
            if (!atEdge) return false;
            // v2.6.2 reclaim guard: hold the physical-override reclaim off for
            // 6 s (v2.6.17b; was 3 s -- too short for slow hand sweeps) on the
            // side focus just exited, so the same push that carried focus away
            // ("cursor goes part way, then snaps home", in a loop) doesn't
            // instantly re-reclaim. Any OTHER edge reclaims immediately.
            NeighborSide edgeSide =
                x >= d.right - 1 ? NeighborSide.Right :
                x <= d.left + 1 ? NeighborSide.Left :
                y >= d.bottom - 1 ? NeighborSide.Down :
                NeighborSide.Up;
            long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (edgeSide == _reclaimGuardSide && nowMs < _reclaimGuardUntil) return false;
            TakeBackFocusLocked($"local mouse override: focus reclaimed at desktop edge ({x},{y})");
            // The reclaimed cursor sits ON the edge: arm hysteresis so the
            // re-armed Owner-mode edge detection doesn't instantly hand off.
            ArmHysteresisForLanding(x, y);
            return true;
        }
    }

    /// <summary>Drop the driven state and take focus back: yield the old
    /// target (it parks its now-stale cursor), unpark locally, and release any
    /// stuck injected buttons. Caller holds _stateLock.</summary>
    private void TakeBackFocusLocked(string reason)
    {
        uint old = _controlledBy;
        if (old != 0)
            TrySend(Packet.Create(PacketType.Yield, _cfg.MachineId, old), old);
        _controlledBy = 0;
        _lastForwardX = -1;
        UnparkCursorLocked();
        Injector.ReleaseAll();
        Log(reason);
        StatusChanged?.Invoke();
    }

    /// <summary>Watchdog tick: reclaim focus if the machine driving me went
    /// silent (its 2 s heartbeats stopped — app dead, machine off, or a
    /// half-open link). 10 s ≈ five missed heartbeats.</summary>
    public bool CheckStaleDriver() => CheckStaleDriver(Environment.TickCount64, 10_000);

    internal bool CheckStaleDriver(long nowMs, long staleAfterMs)
    {
        lock (_stateLock)
        {
            if (_controlledBy == 0) return false;
            if (!_lastPeerRx.TryGetValue(_controlledBy, out long last)) return false;
            if (nowMs - last < staleAfterMs) return false;
            uint old = _controlledBy;
            TakeBackFocusLocked($"driver {old} silent >{staleAfterMs / 1000}s; focus reclaimed locally");
            return true;
        }
    }

    /// <summary>Self-test: pretend the given peer's last packet arrived
    /// `agoMs` ago (driver-silence watchdog coverage).</summary>
    internal void SelfTestBackdateRx(uint peerId, long agoMs)
    {
        lock (_stateLock) _lastPeerRx[peerId] = Environment.TickCount64 - agoMs;
    }

    public void OnKeyEventForward(ushort vk, ushort scan, byte keyFlags)
    {
        uint target;
        lock (_stateLock)
        {
            if (_allMode)
            {
                target = MachineIds.All; // ALL mode: everyone broadcasts to everyone (MWB semantics)
            }
            else
            {
                if (_controlledBy == 0) return;
                target = _controlledBy;
            }
        }
        Packet p = Packet.Create(PacketType.InputKey, _cfg.MachineId, target);
        p.VK = vk;
        p.Scan = scan;
        p.KeyFlags = keyFlags;
        TrySend(p, target);
    }

    public void OnHotkey(HotkeyAction action, int param)
    {
        switch (action)
        {
            case HotkeyAction.SwitchToNeighbor:
                HandleSwitchToNeighborSlot(param);
                break;
            case HotkeyAction.ToggleAllMode:
                HandleToggleAllMode();
                break;
            case HotkeyAction.ToggleSettings:
                SettingsToggleRequested?.Invoke();
                break;
            case HotkeyAction.Quit:
                QuitRequested?.Invoke();
                break;
            case HotkeyAction.TakeBackAndLock:
                HandleTakeBackAndLock();
                break;
            case HotkeyAction.ToggleFocusLock:
                ToggleFocusLockFromUi();
                break;
            case HotkeyAction.CycleFocusLock:
                CycleFocusLockFromUi();
                break;
        }
    }

    // ------------------------------------------------------------------
    // Packet handling (mesh receive threads)
    // ------------------------------------------------------------------

    private void OnPacket(Packet p)
    {
        // Liveness for the driver-silence watchdog (any packet counts).
        lock (_stateLock) _lastPeerRx[p.Src] = Environment.TickCount64;
        try
        {
        switch (p.Type)
        {
            case PacketType.InputMouse: HandleInputMouse(p); break;
            case PacketType.InputKey: HandleInputKey(p); break;
            case PacketType.FocusGrant: HandleFocusGrant(p); break;
            case PacketType.FocusAck: HandleFocusAck(p); break;
            case PacketType.OwnerTook: HandleOwnerTook(p); break;
            case PacketType.Yield: HandleYield(p); break;
            case PacketType.OwnerAll: HandleOwnerAll(p); break;
            case PacketType.Topology: HandleTopology(p); break;
            case PacketType.KeyRotation: HandleKeyRotation(p); break;
            case PacketType.KeyAck: Log($"machine {p.Src} confirmed the new security key"); break;
            case PacketType.FocusLock: HandleFocusLock(p); break;
            case PacketType.AgentCred: HandleAgentCred(p); break;
            case PacketType.SwarmRoster: HandleSwarmRoster(p); break;
            case PacketType.Bye:
                // Peer going away: if it was driving me, take back control.
                lock (_stateLock)
                {
                    if (_controlledBy == p.Src)
                    {
                        _controlledBy = 0;
                        UnparkCursorLocked();
                        Log($"driver {p.Src} said bye; focus reclaimed locally");
                    }
                }
                break;
            case PacketType.Error:
                Log($"peer {p.Src} error code {p.ErrorCode}");
                break;
            default:
                _clipboard?.HandlePacket(p);
                break;
        }
        }
        catch (Exception ex)
        {
            // v2.6.4: a malformed packet or a state race must never take the
            // app (or the whole session) down — log and keep serving.
            Log($"packet dispatch error ({p.Type} from {p.Src}): {ex.Message}");
        }
    }

    private void HandleInputMouse(Packet p)
    {
        if (!_inputControlEnabled) return; // v2.6.5 kill switch: drop forwarded input
        lock (_stateLock) _lastInputPeer = p.Src;
        // Acceptance rule: input from any key-authenticated peer is accepted.
        // A machine only ever receives input from machines that declared it
        // as their driver (_controlledBy), or — in ALL mode — from anyone,
        // because ALL mode broadcasts everyone's input to everyone (MWB
        // semantics: DesMachineID = ID.ALL, receivers accept des == me || ALL
        // from any peer). Multiple simultaneous drivers = "stacked control".

        // NOTE: Move arrives with modifier flags (Move|Relative or Move|Absolute),
        // so this CANNOT be an exact-match switch on the enum — test bits instead.
        uint flags = p.PEvent;
        if ((flags & (int)MouseEvents.Move) != 0)
        {
            if ((flags & (int)MouseEvents.Relative) != 0)
            {
                Injector.MoveRelative(p.PA, p.PB);
                TrackInjectedRelative(p.PA, p.PB);
            }
            else
            {
                Injector.MoveAbsolute(p.PA, p.PB); // PA/PB normalized 0..65535
                TrackInjectedAbsolute(p.PA, p.PB);
            }
            InjectedMouse?.Invoke((MouseEvents)flags, p.PA, p.PB);
        }
        else
        {
            MouseEvents ev = (MouseEvents)flags;
            switch (ev)
            {
                case MouseEvents.LeftDown: Injector.LeftDown(); break;
                case MouseEvents.LeftUp: Injector.LeftUp(); break;
                case MouseEvents.RightDown: Injector.RightDown(); break;
                case MouseEvents.RightUp: Injector.RightUp(); break;
                case MouseEvents.MiddleDown: Injector.MiddleDown(); break;
                case MouseEvents.MiddleUp: Injector.MiddleUp(); break;
                case MouseEvents.Wheel: Injector.Wheel(p.PData); break;
                case MouseEvents.XDown: Injector.XButton(true, Math.Abs(p.PData) == 2 ? 2 : 1); break;
                case MouseEvents.XUp: Injector.XButton(false, Math.Abs(p.PData) == 2 ? 2 : 1); break;
            }
            if (ev != MouseEvents.None)
                InjectedMouse?.Invoke(ev, p.PData, 0);
        }

        // Chain handoff: after moving the (injected) cursor, check whether it
        // reached one of MY edges toward a neighbor — if so, pass focus along.
        CheckChainedEdge();
    }

    private void HandleInputKey(Packet p)
    {
        if (!_inputControlEnabled) return; // v2.6.5 kill switch: drop forwarded input
        lock (_stateLock) _lastInputPeer = p.Src;
        // Acceptance: any authenticated peer (see HandleInputMouse note).
        Injector.Key(p.VK, p.Scan, p.KeyFlags);
        InjectedMouse?.Invoke(MouseEvents.None, 0, p.VK); // reused as "key injected" signal for self-test
    }

    private void HandleFocusGrant(Packet p)
    {
        // p.Src offers focus to ME: I take it, land my cursor, ack, broadcast.
        lock (_stateLock)
        {
            if (!_inputControlEnabled)
            {
                // v2.6.5 kill switch: refuse grants — this machine takes no
                // focus and injects nothing while input control is disabled.
                SendFocusAck(p.Src, ok: false);
                Log($"grant from {p.Src} refused: input control disabled");
                return;
            }
            if (_allMode)
            {
                SendFocusAck(p.Src, ok: false); // ALL mode exits explicitly via hotkey
                return;
            }

            // v2: land on the RIGHT monitor. p.PData indexes into MY OWN
            // monitor list (the peer picked it from the topology I publish);
            // -1 or out of range = legacy virtual-desktop mapping.
            MonitorRect landMonRect;
            if (p.PData >= 0 && p.PData < _myMonitors.Count)
                landMonRect = _myMonitors[p.PData];
            else
            {
                Native.RECT dv = Native.GetVirtualDesktopBounds();
                landMonRect = new MonitorRect(dv.left, dv.top, dv.right - dv.left, dv.bottom - dv.top, true);
            }
            int landX = landMonRect.Left + (int)((long)Math.Clamp(p.PA, 0, 65535) * Math.Max(1, landMonRect.Width) / 65535);
            int landY = landMonRect.Top + (int)((long)Math.Clamp(p.PB, 0, 65535) * Math.Max(1, landMonRect.Height) / 65535);
            // v2.6.13: landing buffer — never land flush against the landing
            // monitor's edge. Grant ratios park the cursor ~10px from the exact
            // boundary the grant came FROM; once the 2s grant-back window
            // expired, any perturbation re-granted straight back ("bounces
            // back to .109 / won't leave"). Pull the landing 48px inside so
            // re-crossing takes a deliberate move.
            const int LAND_BUFFER = 48;
            if (landMonRect.Width > 2 * LAND_BUFFER)
                landX = Math.Clamp(landX, landMonRect.Left + LAND_BUFFER, landMonRect.Left + landMonRect.Width - LAND_BUFFER);
            if (landMonRect.Height > 2 * LAND_BUFFER)
                landY = Math.Clamp(landY, landMonRect.Top + LAND_BUFFER, landMonRect.Top + landMonRect.Height - LAND_BUFFER);
            // v2.6.15 dead-space snap: when the grant's landing monitor is
            // -1/out-of-range the fallback above is the WHOLE virtual desktop,
            // whose rect includes null regions under mismatched-height monitors
            // (ripper's 600px/768px panels leave a void beneath them). A cursor
            // landing there = "disappears into nomans-land / bounces back to
            // center." Never leave it in the void: snap onto the nearest REAL
            // monitor, keeping the landing buffer off its edges.
            if (_myMonitors.Count > 0 && MonitorTopology.At(_myMonitors, landX, landY) is null)
            {
                MonitorRect bestMon = _myMonitors[0];
                double bestD = double.MaxValue;
                foreach (MonitorRect m in _myMonitors)
                {
                    int cx = Math.Clamp(landX, m.Left, m.Left + m.Width - 1);
                    int cy = Math.Clamp(landY, m.Top, m.Top + m.Height - 1);
                    double d = (double)(landX - cx) * (landX - cx) + (double)(landY - cy) * (landY - cy);
                    if (d < bestD) { bestD = d; bestMon = m; }
                }
                landX = bestMon.Width > 2 * LAND_BUFFER
                    ? Math.Clamp(landX, bestMon.Left + LAND_BUFFER, bestMon.Left + bestMon.Width - 1 - LAND_BUFFER)
                    : Math.Clamp(landX, bestMon.Left, bestMon.Left + bestMon.Width - 1);
                landY = bestMon.Height > 2 * LAND_BUFFER
                    ? Math.Clamp(landY, bestMon.Top + LAND_BUFFER, bestMon.Top + bestMon.Height - 1 - LAND_BUFFER)
                    : Math.Clamp(landY, bestMon.Top, bestMon.Top + bestMon.Height - 1);
            }
            // SendInput absolute coords normalize over the WHOLE virtual
            // desktop, so convert the pixel landing spot back.
            Native.RECT vd = Native.GetVirtualDesktopBounds();
            int normX = (int)((long)(landX - vd.left) * 65535 / Math.Max(1, vd.right - vd.left));
            int normY = (int)((long)(landY - vd.top) * 65535 / Math.Max(1, vd.bottom - vd.top));
            // v2.6.2: a machine that parked earlier (Yield / relay park) still
            // has its cursor HIDDEN — unpark before landing or focus arrives
            // on an invisible cursor ("cursor gone / visible on two screens").
            UnparkCursorLocked();
            // v2.6.26: clean button/modifier state on the machine GAINING focus.
            // A handoff can strand a button half-held (down landed natively on the
            // old owner, its up forwarded after the flip); releasing here removes
            // the "phantom right-click / context menu opens at the edge" symptom.
            Injector.ReleaseAll();
            // v2.6.8: arm hysteresis BEFORE the landing move. MoveAbsolute fires
            // a hook move event that must NOT re-trigger a handoff on the landing
            // edge — the old order (move, then arm at the end) let the landing
            // jump re-grant straight back (0.7ms bounce: .109 grants -> ripper
            // lands -> the landing jump re-grants to .109 -> "the mouse never
            // leaves .109"). Armed first, the hook event stays suppressed.
            ArmHysteresisForLanding(landX, landY);
            Injector.MoveAbsolute(normX, normY);
            InjectedMouse?.Invoke(MouseEvents.Move | MouseEvents.Absolute, normX, normY);
            _lastLocalX = landX;
            _lastLocalY = landY;
            // v2.6.10: arm the grant-back window against the granter (p.Src) —
            // see TryEdgeHandoff. Corner landings + forwarded-movement wobble
            // kept bouncing focus straight back ("the mouse won't cross").
            // v2.6.19: 2 s -> 750 ms. The flat 2 s window blocked a deliberate
            // immediate re-crossing ("why can't I leave ripper to the left" —
            // live log: 20+ suppressed grant-backs while the user pushed left
            // 67 px from their fresh landing). 750 ms still covers the historic
            // 300-400 ms grant-back ping-pong with ~2x margin; the 48 px
            // landing buffer + hysteresis + exit-side reclaim guard do the rest.
            _grantBackSourceId = p.Src;
            _grantBackUntil = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond + 750;
            _grantBackAnchorX = landX;
            _grantBackAnchorY = landY;

            // I just took focus — if I was being driven, that relationship
            // ends here. Directed switches to a currently-driven neighbor
            // (hub chip jump-focus, focus-lock re-arm) used to strand a stale
            // _controlledBy: the new owner would keep suppressing its own
            // input and forwarding it to the old driver (double-drive).
            _controlledBy = 0;
            // v2.6.3 P1 (input mirroring): taking focus by grant ALSO ends my
            // own pending grant — its ack is now stale. A stale ack used to
            // pass the pending-target check and flip me straight back to
            // driven, so two machines whose grants crossed ended up MUTUALLY
            // driven: each forwarded its user's moves/clicks/keys to the
            // other, each injected them unconditionally, and owner-took
            // retargeting spread the soup across the whole swarm.
            _pendingGrantTarget = 0;
            _relayParking = false;
            _focusSourceId = p.Src; // v2.6.4: loop fix — fallback won't bounce back to them for 5s
            _tookFocusMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            _lastForwardX = -1; // re-seed delta base

            // (hysteresis arming moved ABOVE the landing move — v2.6.8)

            SendFocusAck(p.Src, ok: true);
            BroadcastOwnerTook();
            Log($"took focus from grant by {p.Src}; cursor landed at {landX},{landY}");
            StatusChanged?.Invoke();
        }
    }

    private void HandleFocusAck(Packet p)
    {
        lock (_stateLock)
        {
            if (!_inputControlEnabled) return; // v2.6.5 kill switch: focus state frozen while disabled
            if (p.Src != _pendingGrantTarget) return;
            _pendingGrantTarget = 0;

            if (p.PData == 0) // refused
            {
                Log($"grant to {p.Src} refused");
                return;
            }

            if (_relayParking)
            {
                // Chaining case: my grant was accepted by the next machine;
                // my own cursor is now stale — park it.
                _relayParking = false;
                ParkCursorLocked();
            }
            else
            {
                // Normal handoff: I become driven by the grant receiver.
                _controlledBy = p.Src;
                _lastForwardX = -1; // re-seed delta base
                ParkCursorLocked();
            }
            Log(_controlledBy != 0 ? $"now driven by {_controlledBy}" : "relay parked");
            StatusChanged?.Invoke();
        }
    }

    private void HandleOwnerTook(Packet p)
    {
        if (!_inputControlEnabled) return; // v2.6.5 kill switch: ignore focus retargeting
        lock (_stateLock)
        {
            if (p.OwnerId == _cfg.MachineId) return;
            // Re-target only if I'm already in the driving chain. Free, idle
            // machines keep their local input (they have their own user!).
            if (_controlledBy != 0 && _controlledBy != p.OwnerId)
            {
                Log($"focus chain re-targeted: {_controlledBy} -> {p.OwnerId}");
                _controlledBy = p.OwnerId;
                _lastForwardX = -1;
                StatusChanged?.Invoke();
            }
        }
    }

    private void HandleYield(Packet p)
    {
        // "You are no longer my input target; park your cursor."
        lock (_stateLock)
        {
            ParkCursorLocked();
            Injector.ReleaseAll();
            Log($"yielded by {p.Src}; cursor parked");
            StatusChanged?.Invoke();
        }
    }

    private void HandleOwnerAll(Packet p)
    {
        lock (_stateLock)
        {
            bool on = p.PData != 0;
            _allMode = on;
            _allHost = on ? p.OwnerId : 0;
            _controlledBy = 0;
            _lastForwardX = -1;
            if (!on) UnparkCursorLocked();
            Log(on ? $"ALL mode ON (host {_allHost})" : "ALL mode OFF");
            StatusChanged?.Invoke();
        }
    }

    private void OnNeighborChanged(uint peerId, bool connected, string detail)
    {
        lock (_stateLock)
        {
            if (connected)
            {
                // v2: publish my monitor layout so the peer can land focus on
                // the RIGHT monitor (per-monitor handoff, not "one big screen").
                SendTopologyTo(peerId);
                // v2.4: re-share agent credentials so a peer's brain can route
                // to us (no-op unless AgentShareWithGrid is on).
                ShareAgentCredTo(peerId);
                // v2.6: master republishes the unified roster on every link-up
                // (covers pairing grants, key rotation, layout drags - all of
                // them end here). Throttled to 1/s inside; no-op on peers.
                BroadcastSwarmRoster();
            }
            else
            {
                // Credential shares are link-scoped: drop them when the link
                // drops. Static (operator-seeded) entries are config-scoped and
                // survive — the agent endpoint is independent of the mesh link.
                bool staticSeeded = false;
                foreach (StaticPeerAgent sp in _cfg.StaticPeerAgents)
                    if (sp != null && sp.MachineId == peerId) { staticSeeded = true; break; }
                if (!staticSeeded) _peerCreds.TryRemove(peerId, out _);
                if (_controlledBy == peerId)
                {
                    _controlledBy = 0;
                    UnparkCursorLocked();
                    Log($"driver {peerId} link lost; focus reclaimed locally ({detail})");
                }
                if (_lastInputPeer == peerId)
                {
                    // The departing peer was injecting input here: release any
                    // button it left logically down (stuck-drag insurance).
                    Injector.ReleaseAll();
                    _lastInputPeer = 0;
                }
                if (_pendingGrantTarget == peerId)
                    _pendingGrantTarget = 0;
                if (_allMode && _allHost == peerId)
                {
                    _allMode = false;
                    _allHost = 0;
                    UnparkCursorLocked();
                }
                StatusChanged?.Invoke();
            }
        }
    }

    // ------------------------------------------------------------------
    // Brain mode (v2.4): agent-credential shares over the mesh link
    // ------------------------------------------------------------------

    /// <summary>Send this machine's agent endpoint credentials (port + token)
    /// to a peer over the encrypted mesh link so the peer's brain can route
    /// calls to us. Opt-in (AgentShareWithGrid); in-memory on the receiving
    /// side; re-sent on every link-up. Never logged raw.</summary>
    internal void ShareAgentCredTo(uint peerId)
    {
        if (!_cfg.AgentModeEnabled) return;
        // v2.6.27: in open mode (agent auth disabled) the share flows even
        // without AgentShareWithGrid - address discovery keeps the grid
        // routable with zero operator seeding, and the token may be empty
        // (the open agent accepts any call).
        bool open = !_cfg.AgentAuthEnabled;
        if (!_cfg.AgentShareWithGrid && !open) return;
        if (_cfg.AgentPort <= 0) return;
        if (string.IsNullOrEmpty(_cfg.AgentToken) && !open) return;
        try
        {
            Packet p = Packet.Create(PacketType.AgentCred, _cfg.MachineId, peerId);
            p.PData = _cfg.AgentPort;
            p.CredBytes = System.Text.Encoding.UTF8.GetBytes(_cfg.AgentToken ?? "");
            _mesh?.SendTo(peerId, p);
            Log($"shared agent credentials with machine {peerId} (brain control)");
        }
        catch (Exception ex) { Log($"agent-cred share failed: {ex.Message}"); }
    }

    /// <summary>Received an AgentCred share: store the peer's agent endpoint
    /// (ip + name from the mesh link, port + token from the packet) so the
    /// brain can route to it. Token never logged.</summary>
    private void HandleAgentCred(Packet p)
    {
        if (p.PData <= 0) return;
        // v2.6.27: an empty token is acceptable when this machine's agent
        // auth is disabled (open grid) - there is nothing to authenticate.
        string token = (p.CredBytes == null || p.CredBytes.Length == 0)
            ? ""
            : System.Text.Encoding.UTF8.GetString(p.CredBytes);
        if (string.IsNullOrEmpty(token) && _cfg.AgentAuthEnabled) return;
        string ip = "127.0.0.1";
        string name = "";
        var link = _mesh?.GetLink(p.Src);
        if (link != null)
        {
            name = link.PeerName ?? "";
            string? ep = link.RemoteEndpoint;
            int colon = ep == null ? -1 : ep.LastIndexOf(':');
            if (ep != null && colon > 0) ip = ep[..colon];
            // IPv4-mapped IPv6 literal ("[::ffff:127.0.0.1]") -> plain IPv4.
            if (ip.Length > 13 && ip.StartsWith("[::ffff:") && ip.EndsWith("]"))
                ip = ip.Substring(8, ip.Length - 9);
        }
        _peerCreds[p.Src] = new PeerCred(name, ip, p.PData, token);
        Log($"machine {p.Src}" + (name.Length > 0 ? $" ({name})" : "") + " shared agent credentials (brain can route to it)");
        // v2.6.27: persist the share for configured neighbors so routing
        // survives link flaps and restarts (static entries are config-scoped
        // and kept by the disconnect cleanup) - no operator re-seeding, ever.
        try { PersistSharedPeerCred(p.Src, name, ip, p.PData, token); }
        catch (Exception ex) { Log($"agent-cred persist failed: {ex.Message}"); }
    }

    /// <summary>v2.6.27: auto-persist an agent credential shared over the mesh
    /// for a machine that is an explicitly configured neighbor. Static entries
    /// are config-scoped: the disconnect cleanup keeps them and startup
    /// re-injects them, so brain routing survives link loss and restarts with
    /// zero operator action. Only paired neighbors are persisted - never a
    /// random mesh peer.</summary>
    private void PersistSharedPeerCred(uint peerId, string name, string ip, int port, string token)
    {
        bool neighbor = false;
        foreach (NeighborConfig n in _cfg.Neighbors)
            if (n.MachineId == peerId && n.IsConfigured) { neighbor = true; break; }
        if (!neighbor) return;
        StaticPeerAgent? existing = null;
        foreach (StaticPeerAgent s in _cfg.StaticPeerAgents)
            if (s != null && s.MachineId == peerId) { existing = s; break; }
        if (existing != null)
        {
            if (string.Equals(existing.Ip, ip, StringComparison.OrdinalIgnoreCase)
                && existing.Port == port && existing.Token == token) return;
            existing.Ip = ip;
            existing.Port = port;
            existing.Token = token;
            if (!string.IsNullOrEmpty(name)) existing.Name = name;
        }
        else
        {
            _cfg.StaticPeerAgents.Add(new StaticPeerAgent
            {
                MachineId = peerId,
                Name = name ?? "",
                Ip = ip,
                Port = port,
                Token = token,
            });
        }
        _cfg.Save();
        Log($"persisted agent credential for machine {peerId} as static peer (routing survives link loss)");
    }

    /// <summary>Inject operator-seeded static peer credentials (v2.5.1) into
    /// the routing store; returns the seeded ids. Invalid entries (own id,
    /// id 0, empty token, port &lt;= 0) are skipped. Config-scoped, not
    /// link-scoped: the disconnect cleanup deliberately keeps them.</summary>
    internal static List<uint> InjectStaticPeers(AppConfig cfg, IDictionary<uint, PeerCred> store)
    {
        var seeded = new List<uint>();
        foreach (StaticPeerAgent sp in cfg.StaticPeerAgents)
        {
            if (sp == null || sp.MachineId == 0 || sp.MachineId == cfg.MachineId) continue;
            if (sp.Port <= 0) continue;
            // v2.6.27: empty-token entries are valid in open mode (agent auth
            // disabled) - the peer's open agent accepts any call.
            if (string.IsNullOrEmpty(sp.Token) && cfg.AgentAuthEnabled) continue;
            store[sp.MachineId] = new PeerCred(sp.Name ?? "", sp.Ip ?? "", sp.Port, sp.Token);
            seeded.Add(sp.MachineId);
        }
        return seeded;
    }

    /// <summary>v2.6 master side: build + broadcast the canonical swarm
    /// roster. The master's own cell is the origin (0,0); neighbors keep
    /// their configured cells. Throttled to 1/s (link-up storms collapse);
    /// no-op when this machine is not the swarm master.</summary>
    internal void BroadcastSwarmRoster()
    {
        if (!IsSwarmMaster) return;
        if ((DateTime.UtcNow - _lastRosterBroadcast).TotalMilliseconds < 1000) return;
        _lastRosterBroadcast = DateTime.UtcNow;
        try
        {
            bool selfAgent = _cfg.AgentModeEnabled && !string.IsNullOrEmpty(_cfg.AgentToken);
            var members = new List<SwarmMember>
            {
                new()
                {
                    Id = _cfg.MachineId, Name = _cfg.MachineName,
                    Ip = SwarmRosterCodec.GetLocalIp(), Port = _cfg.Port,
                    GridX = 0, GridY = 0,
                    Flags = (byte)(SwarmRosterCodec.FMaster
                        | (selfAgent ? SwarmRosterCodec.FAgentReady : 0)
                        | (_cfg.SwarmLayoutSync ? SwarmRosterCodec.FSyncEnabled : 0)),
                },
            };
            foreach (NeighborConfig n in _cfg.Neighbors)
            {
                if (!n.IsConfigured) continue;
                bool syncOn;
                lock (_peerSyncReports) syncOn = !_peerSyncReports.TryGetValue(n.MachineId, out bool r) || r;
                members.Add(new SwarmMember
                {
                    Id = n.MachineId, Name = n.Name ?? "", Ip = n.Host ?? "", Port = (int)n.Port,
                    GridX = n.GridX, GridY = n.GridY,
                    Flags = (byte)((_peerCreds.ContainsKey(n.MachineId) ? SwarmRosterCodec.FAgentReady : 0)
                        | (syncOn ? SwarmRosterCodec.FSyncEnabled : 0)),
                });
            }
            Packet p = Packet.Create(PacketType.SwarmRoster, _cfg.MachineId, MachineIds.All);
            p.RosterBytes = SwarmRosterCodec.Build(_cfg.MachineId, members);
            // Store locally too: BrainServer's `machines` merge lists the WHOLE
            // swarm from the master side (peers adopt via HandleSwarmRoster).
            lock (_stateLock) _swarmRoster = members;
            _mesh?.SendToAll(p);
            Log($"swarm roster broadcast: {members.Count} member(s), master {_cfg.MachineId}");
        }
        catch (Exception ex) { Log($"swarm roster broadcast failed: {ex.Message}"); }
    }

    /// <summary>v2.6 peer side: adopt the master's canonical roster. Builds
    /// the unified neighbor set (cells RELATIVE to my canonical cell), and
    /// when it differs from the local config persists it + reloads the mesh
    /// so links dial every swarm member. The Unchanged guard makes adoption
    /// idempotent - the master rebroadcasts on every link-up and peers that
    /// already match simply ignore it (no feedback loop).

    /// Layout sync OFF (dev mode): keep the local layout, but tell the master
    /// so it can SEE who is unsynced (1-member state report; no adoption).</summary>
    private void HandleSwarmRoster(Packet p)
    {
        var parsed = SwarmRosterCodec.Parse(p.RosterBytes);
        if (parsed == null) { Log($"machine {p.Src} sent a malformed swarm roster (ignored)"); return; }
        (uint masterId, List<SwarmMember> members) = parsed.Value;

        // (a) State report from a peer (master-side): 1-member roster whose
        // entry is the sender; FSyncEnabled tells us whether it honors the
        // canonical layout. Record + log; never adopt a report.
        if (members.Count == 1 && members[0].Id == p.Src && p.Src != _cfg.MachineId && p.Src != masterId)
        {
            bool honors = (members[0].Flags & SwarmRosterCodec.FSyncEnabled) != 0;
            lock (_peerSyncReports) _peerSyncReports[p.Src] = honors;
            Log(honors
                ? $"machine {p.Src} reports layout sync ENABLED"
                : $"machine {p.Src} reports layout sync DISABLED (dev mode - edges may misbehave)");
            return;
        }
        // (b) My own broadcast echoed back.
        if (masterId == _cfg.MachineId) return;
        // (c) I am the master: never adopt someone else's roster.
        if (IsSwarmMaster)
        {
            Log($"ignoring swarm roster from machine {p.Src}: I am the swarm master");
            return;
        }

        SwarmMember? me = null;
        foreach (SwarmMember m in members) if (m.Id == _cfg.MachineId) { me = m; break; }
        if (me == null)
        {
            Log($"swarm roster (master {masterId}) does not include machine {_cfg.MachineId} (ignored)");
            return;
        }

        lock (_stateLock) { _swarmMasterId = masterId; _swarmRoster = members; }

        if (!_cfg.SwarmLayoutSync)
        {
            // Dev mode: keep the local layout; report unsynced state to the
            // master (unicast) so the operator can see who opted out.
            Log("swarm roster received - layout sync is DISABLED (dev mode): keeping the local layout");
            try
            {
                var selfRep = new SwarmMember
                {
                    Id = _cfg.MachineId, Name = _cfg.MachineName,
                    Ip = SwarmRosterCodec.GetLocalIp(), Port = _cfg.Port,
                    GridX = me.GridX, GridY = me.GridY, Flags = 0, // FSyncEnabled clear = "I am unsynced"
                };
                Packet rp = Packet.Create(PacketType.SwarmRoster, _cfg.MachineId, masterId);
                rp.RosterBytes = SwarmRosterCodec.Build(masterId, new List<SwarmMember> { selfRep });
                TrySend(rp, masterId);
            }
            catch { /* best effort */ }
            return;
        }

        List<NeighborConfig>? views = SwarmRosterCodec.PeerViews(_cfg.MachineId, members);
        if (views == null) return;

        // v2.6.7 absolute layout: remember my OWN canonical cell too — the UI
        // draws my topology there and handoff geometry resolves relative to it.
        (int SX, int SY)? selfCell = SwarmRosterCodec.SelfCell(_cfg.MachineId, members);
        bool selfMoved = selfCell != null
            && (selfCell.Value.SX != _cfg.SelfGridX || selfCell.Value.SY != _cfg.SelfGridY);

        // Empty roster IPs (master DNS hiccup) must not wipe a known-good
        // endpoint: keep the currently configured host for that member.
        foreach (NeighborConfig v in views)
        {
            if (!string.IsNullOrEmpty(v.Host)) continue;
            foreach (NeighborConfig cur in _cfg.Neighbors)
                if (cur.IsConfigured && cur.MachineId == v.MachineId && !string.IsNullOrEmpty(cur.Host))
                { v.Host = cur.Host; break; }
        }

        if (SwarmRosterCodec.Unchanged(_cfg.Neighbors, views) && !selfMoved) return;

        int before = _cfg.Neighbors.Count(n => n.IsConfigured);
        Log($"swarm roster adopted (master {masterId}): {before} -> {views.Count} neighbor(s); reloading mesh for the unified grid");
        _cfg.Neighbors = views;
        if (selfCell != null) { _cfg.SelfGridX = selfCell.Value.SX; _cfg.SelfGridY = selfCell.Value.SY; }
        try { _cfg.Save(); } catch (Exception ex) { Log($"roster config save failed: {ex.Message}"); }
        lock (_stateLock) _swarmRosterGen++;
        // Small jitter (key-rotation pattern) so a whole swarm adopting at
        // once does not reconnect-storm the master.
        int jitterMs = Random.Shared.Next(200, 900);
        _ = Task.Run(async () =>
        {
            await Task.Delay(jitterMs);
            ReloadMesh();
        });
        StatusChanged?.Invoke();
    }

    // ------------------------------------------------------------------
    // Edge handoff (free machine -> neighbor)
    // ------------------------------------------------------------------

    // v2.6.27: per-side wall-log throttle (see TryEdgeHandoff).
    private readonly System.Collections.Generic.Dictionary<NeighborSide, DateTime> _lastWallLogUtc = new();

    private void TryEdgeHandoff(int x, int y, int lastX, int lastY)
    {
        if (!_inputControlEnabled) return; // v2.6.5 kill switch: no handoffs out
        if (_lockTarget != 0) return; // focus locked grid-wide: no handoffs in or out
        long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        if (now - _lastHandoffMs < 120) return; // debounce (v2.6.12: 250->120ms — snappier re-crossings; flat grant-back window + reclaim guard cover the rest)

        Native.RECT d = Native.GetVirtualDesktopBounds();
        // v2.6.2: direction-aware edge resolution (pure helper, self-tested).
        // The old direction-ignoring fallback granted an edge hit even while
        // the cursor was moving AWAY from it — boundary jitter re-granted
        // focus every few ms (grant storms / oscillation).
        int dx = lastX >= 0 ? x - lastX : 0;
        int dy = lastY >= 0 ? y - lastY : 0;
        NeighborSide? side = MonitorTopology.EdgeSideForTravel(
            dx, dy, x >= d.right - 1, x <= d.left + 1, y >= d.bottom - 1, y <= d.top + 1);
        if (side == null) return;
        NeighborSide s = side.Value;
        if (s == _suppressSide) return; // hysteresis (RESTORED v2.6.21: removing this in 2.6.20 unleashed a boundary oscillation storm — see version notes)

        // Warp zone (v2.1): when this side has an enabled zone, the cursor may
        // only cross INSIDE the band; elsewhere the edge is a hard stop.
        WarpZone? zone = _cfg.ZoneFor(s);
        if (zone != null && !WarpZoneLogic.InZone(zone, s, x, y, d.left, d.top, d.right, d.bottom))
            return;

        NeighborConfig? neighbor = MonitorTopology.PickNeighborForExit(_cfg.Neighbors, s, _cfg.SelfGridX, _cfg.SelfGridY);
        NeighborSide landSide = s;
        if (neighbor == null || neighbor.MachineId == _cfg.MachineId
            || _mesh == null || !_mesh.GetStatuses().Any(st => st.Config.MachineId == neighbor.MachineId && st.State == Net.LinkState.Connected))
        {
            // v2.6.6: void edge = WALL. The old "nearest connected neighbor in
            // any direction" fallback teleported the cursor to a machine on the
            // OPPOSITE side of the desktop: pushing Down on .109 (nothing below
            // it) fell back to ripper on the LEFT and warped the cursor across
            // the swarm — the user fought it with physical override and the
            // fleet oscillated (grant/reclaim every ~200ms). Exits only go to a
            // neighbor actually in that direction; everywhere else is a hard
            // stop, exactly like a real monitor wall.
            // v2.6.27: rate-limit the wall log - a cursor resting on a
            // no-neighbor edge hits this every hook tick (megabytes/hour).
            DateTime lastWall = _lastWallLogUtc.TryGetValue(s, out DateTime lw) ? lw : DateTime.MinValue;
            if ((DateTime.UtcNow - lastWall).TotalSeconds >= 2.0)
            {
                _lastWallLogUtc[s] = DateTime.UtcNow;
                Log($"edge handoff to {s}: no connected neighbor in that direction - hard stop (wall)");
            }
            return;
        }

        // v2.6.10: post-landing grant-back window (RESTORED v2.6.21 — removing it
        // in 2.6.20 unleashed the boundary oscillation storm; the window + the
        // suppress hysteresis above are the damping that keeps a hand working at
        // the ripper<->laptop boundary from ping-ponging focus every ~0.4s).
        long gbNowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        if (neighbor.MachineId == _grantBackSourceId && gbNowMs < _grantBackUntil)
        {
            Native.GetCursorPos(out Native.POINT gbPt);
            int gbDist = _grantBackAnchorX < 0
                ? 0
                : Math.Abs(gbPt.x - _grantBackAnchorX) + Math.Abs(gbPt.y - _grantBackAnchorY);
            Log($"grant-back to machine {neighbor.MachineId} suppressed (post-landing window, {gbDist}px from landing)");
            return;
        }

        // Landing ratios (v2, monitor-aware): the across-axis position is
        // preserved proportionally WITHIN THE MONITOR the cursor is leaving —
        // normalizing over the whole virtual desktop treated every PC as one
        // big screen and landed cursors on the wrong monitor (stray clicks).
        // The along-axis lands at the far edge of the target monitor. The
        // target monitor index comes from the peer's published topology
        // (-1 = peer hasn't published one; legacy virtual-desktop mapping).
        MonitorRect? myMon = MonitorTopology.At(_myMonitors, x, y);
        int refLeft, refTop, refW, refH;
        if (myMon is MonitorRect mm)
        {
            refLeft = mm.Left; refTop = mm.Top;
            refW = Math.Max(1, mm.Width); refH = Math.Max(1, mm.Height);
        }
        else
        {
            refLeft = d.left; refTop = d.top;
            refW = Math.Max(1, d.right - d.left); refH = Math.Max(1, d.bottom - d.top);
        }

        int ratioX, ratioY;
        switch (landSide)
        {
            case NeighborSide.Right:
                ratioX = 512; ratioY = (int)((long)(y - refTop) * 65535 / refH); break;
            case NeighborSide.Left:
                ratioX = 65000; ratioY = (int)((long)(y - refTop) * 65535 / refH); break;
            case NeighborSide.Down:
                ratioY = 512; ratioX = (int)((long)(x - refLeft) * 65535 / refW); break;
            default: // Up
                ratioY = 65000; ratioX = (int)((long)(x - refLeft) * 65535 / refW); break;
        }
        if (zone != null) WarpZoneLogic.ApplyLanding(zone, ref ratioX, ref ratioY);
        int landMonitor = PickLandingMonitorIndex(neighbor.MachineId, landSide, myMon);

        _lastHandoffMs = now;
        _pendingGrantTarget = neighbor.MachineId;
        _suppressSide = s;
        _suppressAnchorX = x;
        _suppressAnchorY = y;
        _reclaimGuardSide = s;
        // v2.6.17b: 3 s -> 6 s. Observed tail-crossing reclaims (the hand keeps
        // moving the source machine after the crossing; the hidden tracked
        // cursor drifts into MY edge) landed ~3.6 s after the handoff -- just
        // past the old guard -- stealing focus back and yanking the cursor.
        _reclaimGuardUntil = now + 6000;

        // If I'm currently driven by someone, they must stop (and park).
        if (_controlledBy != 0)
            TrySend(Packet.Create(PacketType.Yield, _cfg.MachineId, _controlledBy), _controlledBy);

        _relayParking = false;
        SendFocusGrant(neighbor.MachineId, ratioX, ratioY, landMonitor);
        Log($"edge handoff: granting focus to machine {neighbor.MachineId} ({s})");
    }

    /// <summary>Chain handoff from the DRIVEN side: my injected cursor reached
    /// my edge toward a neighbor. Pass focus along without dropping the chain.</summary>
    private void CheckChainedEdge()
    {
        lock (_stateLock)
        {
            if (!_inputControlEnabled) return; // v2.6.5 kill switch: no chain handoffs
            if (_allMode) return;
            if (_lockTarget != 0) return; // focus locked: chain handoffs suspended
            // v2.6.4 (P1 loop fix): landing cooldown. A chain firing within
            // ~1.2s of taking focus bounces straight back at the machine that
            // just granted me — that grant/chain feedback loop seized the
            // whole swarm (focus flipping every ~300ms, input mirrored).
            long chainNowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (chainNowMs - _tookFocusMs < 1200) return;
            if (!Native.GetCursorPos(out Native.POINT pt)) return;
            Native.RECT d = Native.GetVirtualDesktopBounds();

            // v2.6.2: the landing hysteresis must also clear when the INJECTED
            // cursor moves inward — this is the only per-move path on a machine
            // with no local user, and without it a landing suppress arms
            // forever and the machine can never chain back (edge deadlock).
            if (_suppressSide != (NeighborSide)(-1)
                && (Math.Abs(pt.x - _suppressAnchorX) > 64 || Math.Abs(pt.y - _suppressAnchorY) > 64))
                _suppressSide = (NeighborSide)(-1);

            NeighborSide? sideOpt = null;
            if (pt.x >= d.right - 1) sideOpt = NeighborSide.Right;
            else if (pt.x <= d.left + 1) sideOpt = NeighborSide.Left;
            else if (pt.y >= d.bottom - 1) sideOpt = NeighborSide.Down;
            else if (pt.y <= d.top + 1) sideOpt = NeighborSide.Up;
            if (sideOpt == null) return;
            NeighborSide side = sideOpt.Value; // explicit local — flow analysis
            // does not reliably narrow the compared nullable below.
            if (side == _suppressSide) return;

            WarpZone? zone = _cfg.ZoneFor(side);
            if (zone != null && !WarpZoneLogic.InZone(zone, side, pt.x, pt.y, d.left, d.top, d.right, d.bottom))
                return; // outside this side's warp band — hold the chain

            NeighborConfig? neighbor = MonitorTopology.PickNeighborForExit(_cfg.Neighbors, side, _cfg.SelfGridX, _cfg.SelfGridY);
            NeighborSide landSide = side;
            if (neighbor == null || neighbor.MachineId == _cfg.MachineId
                || _mesh == null || !_mesh.GetStatuses().Any(st => st.Config.MachineId == neighbor.MachineId && st.State == Net.LinkState.Connected))
            {
                // v2.6.6: void edge = WALL for chained cursors too. The old
                // any-direction fallback chained focus to a machine on the
                // opposite side of the desktop (instant wrong-direction warp).
                // Hold focus here instead; the local user reclaims naturally.
                Log($"chained edge handoff at {side}: no connected neighbor in that direction - holding (wall)");
                return;
            }

            MonitorRect? myMon = MonitorTopology.At(_myMonitors, pt.x, pt.y);
            int refLeft, refTop, refW, refH;
            if (myMon is MonitorRect mm)
            {
                refLeft = mm.Left; refTop = mm.Top;
                refW = Math.Max(1, mm.Width); refH = Math.Max(1, mm.Height);
            }
            else
            {
                refLeft = d.left; refTop = d.top;
                refW = Math.Max(1, d.right - d.left); refH = Math.Max(1, d.bottom - d.top);
            }

            int ratioX, ratioY;
            switch (landSide)
            {
                case NeighborSide.Right: ratioX = 512; ratioY = (int)((long)(pt.y - refTop) * 65535 / refH); break;
                case NeighborSide.Left: ratioX = 65000; ratioY = (int)((long)(pt.y - refTop) * 65535 / refH); break;
                case NeighborSide.Down: ratioY = 512; ratioX = (int)((long)(pt.x - refLeft) * 65535 / refW); break;
                default: ratioY = 65000; ratioX = (int)((long)(pt.x - refLeft) * 65535 / refW); break;
            }
            if (zone != null) WarpZoneLogic.ApplyLanding(zone, ref ratioX, ref ratioY);
            int landMonitor = PickLandingMonitorIndex(neighbor.MachineId, landSide, myMon);

            _suppressSide = side;
            _suppressAnchorX = pt.x;
            _suppressAnchorY = pt.y;
            _reclaimGuardSide = side;
            // v2.6.19: 3 s -> 6 s — consistency with TryEdgeHandoff (v2.6.18):
            // tail-crossing drift (the hand keeps moving the source machine)
            // applies to chained handoffs too; observed live at +3.6 s.
            _reclaimGuardUntil = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond + 6000;
            // v2.6.11: the grant-back window must guard the chain path too —
            // the .109 ping-pong rode "chained edge handoff: granting focus
            // onward" straight past the TryEdgeHandoff-only guard.
            long cbNowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (neighbor.MachineId == _grantBackSourceId && cbNowMs < _grantBackUntil)
            {
                Log($"chained grant-back to machine {neighbor.MachineId} suppressed (post-landing window)");
                return;
            }
            _pendingGrantTarget = neighbor.MachineId;
            _relayParking = true; // on ack: park my (now stale) cursor
            SendFocusGrant(neighbor.MachineId, ratioX, ratioY, landMonitor);
            Log($"chained edge handoff: granting focus onward to machine {neighbor.MachineId}");
        }
    }

    private void HandleSwitchToNeighborSlot(int slot)
    {
        // Ctrl+Alt+F1..F4 -> neighbor slots in Side order (Left,Right,Up,Down).
        NeighborSide[] sides = { NeighborSide.Left, NeighborSide.Right, NeighborSide.Up, NeighborSide.Down };
        if (slot < 0 || slot >= sides.Length) return;
        NeighborConfig? neighbor = _cfg.Neighbors.FirstOrDefault(n => n.IsConfigured && n.Side == sides[slot]);
        if (neighbor == null) { Log($"hotkey slot {slot + 1}: no neighbor configured"); return; }
        RequestFocusTo(neighbor.MachineId);
    }

    /// <summary>Ask a neighbor to take input focus (hotkeys, tray menu, self-test).
    /// This machine yields: it stops driving anyone, the neighbor lands its cursor
    /// mid-screen, and this machine becomes driven by the neighbor.
    /// Ignored while the grid is focus-locked (Ctrl+Alt+L unlocks).</summary>
    public void RequestFocusTo(uint neighborId)
    {
        lock (_stateLock)
        {
            if (_lockTarget != 0)
            {
                Log($"focus request to machine {neighborId} ignored — grid is focus-locked (Ctrl+Alt+L unlocks)");
                return;
            }
            RequestFocusToCore(neighborId);
        }
    }

    /// <summary>Ungated core of RequestFocusTo — the focus-lock machinery
    /// routes input through here while the grid is locked.</summary>
    private void RequestFocusToCore(uint neighborId)
    {
        if (!_inputControlEnabled) return; // v2.6.5 kill switch: no directed focus requests
        if (neighborId == _cfg.MachineId) return;
        lock (_stateLock)
        {
            if (_allMode) return; // exit ALL mode first
            if (_controlledBy != 0)
                TrySend(Packet.Create(PacketType.Yield, _cfg.MachineId, _controlledBy), _controlledBy);
            _controlledBy = 0;
            _lastForwardX = -1;
            _pendingGrantTarget = neighborId;
            _relayParking = false;
            // v2: land at the center of the peer's PRIMARY monitor — not the
            // center of their whole virtual desktop (which could be monitor
            // #3 of 4 on a big multi-screen wall).
            int landMon = -1;
            if (_peerTopology.TryGetValue(neighborId, out List<MonitorRect>? peerMonos) && peerMonos.Count > 0)
            {
                landMon = peerMonos.FindIndex(m => m.IsPrimary);
                if (landMon < 0) landMon = 0;
            }
            SendFocusGrant(neighborId, 32768, 32768, landMon);
            Log($"requesting focus from machine {neighborId}");
        }
    }

    // ------------------------------------------------------------------
    // Focus lock (v2.1): pin ALL grid input to one machine
    // ------------------------------------------------------------------

    /// <summary>Machine the grid input is locked to (0 = unlocked).</summary>
    public uint FocusLockedTo
    {
        get { lock (_stateLock) return _lockTarget; }
    }

    /// <summary>Who set the current lock (0 = local / cleared).</summary>
    public uint FocusLockIssuer
    {
        get { lock (_stateLock) return _lockIssuer; }
    }

    /// <summary>Ctrl+Alt+L / tray: lock focus to THIS machine, or unlock when
    /// it is already locked here. Broadcasts FocusLock and applies locally.</summary>
    public void ToggleFocusLockFromUi()
    {
        lock (_stateLock)
        {
            if (_lockTarget == _cfg.MachineId) BroadcastFocusLock(0);
            else BroadcastFocusLock(_cfg.MachineId);
        }
    }

    /// <summary>Ctrl+Alt+Shift+L / tray: move the lock to the next machine in
    /// the grid (this PC first, then configured neighbors by id, wrapping).</summary>
    public void CycleFocusLockFromUi()
    {
        List<uint> order = new() { _cfg.MachineId };
        foreach (NeighborConfig n in _cfg.Neighbors
                     .Where(n => n.IsConfigured && n.MachineId != _cfg.MachineId)
                     .OrderBy(n => n.MachineId))
            order.Add(n.MachineId);
        if (order.Count < 2)
        {
            Log("focus-lock cycle: no other machines in the grid — use Ctrl+Alt+L");
            return;
        }
        lock (_stateLock)
        {
            int idx = order.IndexOf(_lockTarget);
            BroadcastFocusLock(order[(idx + 1) % order.Count]);
        }
    }

    /// <summary>Broadcast + locally apply a focus-lock state. Callers hold
    /// _stateLock (Monitor is reentrant, so the nested locks below are safe).</summary>
    private void BroadcastFocusLock(uint targetId)
    {
        if (_mesh != null)
        {
            try
            {
                Packet p = Packet.Create(PacketType.FocusLock, _cfg.MachineId, MachineIds.All);
                p.PData = (int)targetId;
                p.OwnerId = _cfg.MachineId;
                _mesh.SendToAll(p);
            }
            catch (Exception ex) { Log($"focus-lock broadcast failed: {ex.Message}"); }
        }
        ApplyFocusLock(targetId, _cfg.MachineId);
        Log(targetId == 0
            ? "focus lock: OFF (handoffs re-armed)"
            : targetId == _cfg.MachineId
                ? $"focus lock: ON — input pinned to THIS machine ({_cfg.MachineId})"
                : $"focus lock: ON — input pinned to machine {targetId} (set by {_cfg.MachineId})");
        StatusChanged?.Invoke();
    }

    private void HandleFocusLock(Packet p)
    {
        ApplyFocusLock((uint)p.PData, p.Src);
        StatusChanged?.Invoke();
    }

    /// <summary>Apply a grid-wide focus-lock state (0 = unlock). The lock
    /// target owns input; every other machine routes its local input to the
    /// target and ALL handoffs stay suspended until unlock. Idempotent — the
    /// issuer applies it directly, peers apply it from the broadcast.</summary>
    private void ApplyFocusLock(uint target, uint issuer)
    {
        lock (_stateLock)
        {
            _lockTarget = target;
            _lockIssuer = target == 0 ? 0 : issuer;

            if (target == 0) return; // unlock: focus stays put, handoffs re-arm

            if (target == _cfg.MachineId)
            {
                // I am the lock target: I own input. If I was driven, take back.
                if (_controlledBy != 0)
                {
                    TrySend(Packet.Create(PacketType.Yield, _cfg.MachineId, _controlledBy), _controlledBy);
                    _controlledBy = 0;
                    _lastForwardX = -1;
                    UnparkCursorLocked();
                }
            }
            else if (_controlledBy != target && !_allMode)
            {
                // Route my input to the target (yields first if someone else
                // drives me). No-op when already driven by the target.
                RequestFocusToCore(target);
            }
        }
    }

    /// <summary>Self-test: take focus back locally without the Win+L injection
    /// (same state changes as HandleTakeBackAndLock minus the lock).</summary>
    public bool SelfTestTakeBack()
    {
        lock (_stateLock)
        {
            if (_controlledBy == 0) return false;
            uint oldDriver = _controlledBy;
            TrySend(Packet.Create(PacketType.Yield, _cfg.MachineId, oldDriver), oldDriver);
            _controlledBy = 0;
            _lastForwardX = -1;
            UnparkCursorLocked();
            return true;
        }
    }

    private void HandleToggleAllMode()
    {
        lock (_stateLock)
        {
            if (!_allMode)
            {
                _allMode = true;
                _allHost = _cfg.MachineId;
                _controlledBy = 0;
                _lastForwardX = -1;
                Packet p = Packet.Create(PacketType.OwnerAll, _cfg.MachineId, MachineIds.All);
                p.OwnerId = _cfg.MachineId;
                p.PData = 1;
                _mesh?.SendToAll(p);
                Log("ALL mode ON (I am the host)");
            }
            else
            {
                _allMode = false;
                _allHost = 0;
                UnparkCursorLocked();
                Packet p = Packet.Create(PacketType.OwnerAll, _cfg.MachineId, MachineIds.All);
                p.OwnerId = 0;
                p.PData = 0;
                _mesh?.SendToAll(p);
                Log("ALL mode OFF");
            }
            StatusChanged?.Invoke();
        }
    }

    // ------------------------------------------------------------------
    // Key rotation (v2) — the "re-typing the key on every PC" fix. One
    // click rotates the grid key; every CONNECTED peer receives it over the
    // wire (authenticated under the old key), saves it, acks, and restarts
    // its mesh. Offline peers keep the old key and must re-join through a
    // pairing window (tray -> "Pair new PC...").
    // ------------------------------------------------------------------

    /// <summary>Rotate the grid-wide security key from the tray/UI.</summary>
    public void RotateKeyFromUi(string? explicitKey = null)
    {
        string newKey = string.IsNullOrWhiteSpace(explicitKey) ? AppConfig.GenerateKey() : explicitKey!.Trim();
        lock (_stateLock)
        {
            _cfg.Key = newKey;
            _cfg.Save();
            // Focus state resets — the mesh is about to restart.
            _controlledBy = 0;
            _allMode = false;
            _allHost = 0;
            _lastForwardX = -1;
            _pendingGrantTarget = 0;
            _relayParking = false;
            UnparkCursorLocked();
        }
        BroadcastKeyRotation(newKey);
        Log("security key rotated; mesh restarting on the new key");
        // Let the broadcast flush, then rebuild the mesh on the new key.
        _ = Task.Run(async () =>
        {
            await Task.Delay(1200);
            ReloadMesh();
        });
        StatusChanged?.Invoke();
    }

    /// <summary>Tell every connected peer the new key (used by rotation and
    /// by the pairing host form when it rotates before opening a window).</summary>
    public void BroadcastKeyRotation(string newKey)
    {
        Packet p = Packet.Create(PacketType.KeyRotation, _cfg.MachineId, MachineIds.All);
        p.KeyBytes = Encoding.UTF8.GetBytes(newKey);
        try { _mesh?.SendToAll(p); }
        catch (Exception ex) { Log($"key rotation broadcast failed: {ex.Message}"); }
    }

    private void HandleKeyRotation(Packet p)
    {
        string? newKey = p.KeyBytes is { Length: > 0 } kb ? Encoding.UTF8.GetString(kb) : null;
        if (string.IsNullOrWhiteSpace(newKey) || newKey.Length < 12)
        {
            Log($"ignoring malformed KeyRotation from {p.Src}");
            return;
        }
        // The packet is GCM-authenticated under the CURRENT key — only a
        // key-holder (a real peer) could have sent this.
        _cfg.Key = newKey;
        _cfg.Save();
        // Ack FIRST (still on the old key, so the rotator can read it), then
        // restart on the new one after a small jitter (avoids reconnect
        // storms when many peers rotate at once).
        try { _mesh?.SendTo(p.Src, Packet.Create(PacketType.KeyAck, _cfg.MachineId, p.Src)); }
        catch { }
        Log($"security key rotated by {p.Src}; mesh restarting on the new key");
        lock (_stateLock)
        {
            _controlledBy = 0;
            _allMode = false;
            _allHost = 0;
            _lastForwardX = -1;
            _pendingGrantTarget = 0;
            _relayParking = false;
            UnparkCursorLocked();
        }
        int jitterMs = Random.Shared.Next(300, 1500);
        _ = Task.Run(async () =>
        {
            await Task.Delay(jitterMs);
            ReloadMesh();
        });
        StatusChanged?.Invoke();
    }

    /// <summary>Tear down the mesh and rebuild it from the (possibly changed)
    /// config — used after key rotation. Input hooks and clipboard stay up;
    /// peers reconnect via the normal dial rules.</summary>
    private void ReloadMesh()
    {
        try { _mesh?.Dispose(); } catch { }
        lock (_stateLock)
        {
            _mesh = null;
            _peerTopology.Clear();
            Mesh mesh = new(_cfg);
            mesh.PacketReceived += OnPacket;
            mesh.NeighborChanged += OnNeighborChanged;
            mesh.StatusChanged += () => StatusChanged?.Invoke();
            _mesh = mesh;
        }
        try
        {
            _mesh.Start();
            Log("mesh restarted (config reloaded)");
        }
        catch (Exception ex) { Log($"mesh restart failed: {ex.Message}"); }
        StatusChanged?.Invoke();
    }

    private void HandleTakeBackAndLock()
    {
        lock (_stateLock)
        {
            if (_controlledBy == 0 && !_allMode) return; // free already: Win+L passes through natively

            uint oldDriver = _controlledBy;
            if (oldDriver != 0)
                TrySend(Packet.Create(PacketType.Yield, _cfg.MachineId, oldDriver), oldDriver);

            _controlledBy = 0;
            _allMode = false;
            _allHost = 0;
            _lastForwardX = -1;
            UnparkCursorLocked();
            Log("focus taken back locally (Win+L)");
            StatusChanged?.Invoke();

            // Re-inject Win+L locally so the machine actually locks.
            Injector.Key(0x5B, Native.MapVirtualKey(0x5B, Native.MAPVK_VK_TO_VSC), 0);
            Injector.Key(0x5B, Native.MapVirtualKey(0x5B, Native.MAPVK_VK_TO_VSC), 1);
        }
    }

    // ------------------------------------------------------------------
    // Cursor parking
    // ------------------------------------------------------------------

    /// <summary>v2.6.22: timer tick — keep the parked cursor hidden while this
    /// machine is driven. No-ops (cheap) whenever the cursor is legitimately
    /// visible (Owner / ALL mode / kill switch). Never throws: a debug helper
    /// must not be able to crash the session.</summary>
    private void EnforceCursorParked()
    {
        try
        {
            // Cheap, drift-free re-assert while parked. The REAL hide is the
            // system-cursor blanking done in ParkCursor (persists until unpark);
            // this just re-applies the ShowCursor counter in any context that
            // still honours it. Check+act under one lock hold so it can never
            // re-hide after UnparkCursor has shown the cursor.
            lock (_stateLock)
            {
                if (_cursorParked && _inputControlEnabled)
                    InputHooks.EnsureCursorHidden();
            }
        }
        catch { /* enforcement must never break the session */ }
    }

    private void ParkCursorLocked()
    {
        if (_cursorParked) return;
        _cursorParked = true;
        _lastForwardX = -1;
        InputHooks.ParkCursor();
        // v2.6.2: release buttons we were physically holding. A down that
        // landed natively (Owner) whose up arrives AFTER we became Driven is
        // forwarded instead of released locally — a stuck button that paints
        // context menus / drags everywhere ("right-clicks at the edge"). The
        // mirror case (remote down, local up) is covered by the Yield/reclaim
        // ReleaseAll paths.
        Injector.ReleaseAll();
    }

    private void UnparkCursorLocked()
    {
        if (!_cursorParked) return;
        _cursorParked = false;
        InputHooks.UnparkCursor();
        if (Native.GetCursorPos(out Native.POINT pt))
        {
            _lastLocalX = pt.x;
            _lastLocalY = pt.y;
        }
    }

    private void ArmHysteresisForLanding(int landX, int landY)
    {
        // v2.6.22: the arm zone MUST cover the landing buffer. LAND_BUFFER
        // (v2.6.13) parks the cursor 48px inside the landing edge, but this
        // zone was still 24px (v2.6.1, when landings inset only ~8-15px) — so
        // it NEVER armed on a real landing and the cursor was free to re-cross
        // the same edge ~1s later (the ripper<->gateway grant/take-back fight).
        // 56px > 48px buffer re-arms the suppressor; the 64px-inward clear
        // threshold still bounds it, so a deliberate move back still works.
        Native.RECT d = Native.GetVirtualDesktopBounds();
        if (landX <= d.left + 56) { _suppressSide = NeighborSide.Left; }
        else if (landX >= d.right - 56) { _suppressSide = NeighborSide.Right; }
        else if (landY <= d.top + 56) { _suppressSide = NeighborSide.Up; }
        else if (landY >= d.bottom - 56) { _suppressSide = NeighborSide.Down; }
        else _suppressSide = (NeighborSide)(-1);
        _suppressAnchorX = landX;
        _suppressAnchorY = landY;
    }

    // ------------------------------------------------------------------
    // Injected-position tracking + self-test helpers
    // ------------------------------------------------------------------

    private void TrackInjectedRelative(int dx, int dy)
    {
        if (!Native.GetCursorPos(out Native.POINT pt)) return;
        _lastLocalX = pt.x;
        _lastLocalY = pt.y;
    }

    private void TrackInjectedAbsolute(int normX, int normY)
    {
        Native.RECT d = Native.GetVirtualDesktopBounds();
        _lastLocalX = d.left + (int)((long)normX * (d.right - d.left) / 65535);
        _lastLocalY = d.top + (int)((long)normY * (d.bottom - d.top) / 65535);
    }

    /// <summary>Self-test: programmatically trigger an edge handoff (bypasses
    /// the physical cursor). Same code path the hook uses.</summary>
    public bool SelfTestTriggerHandoff(NeighborSide side)
    {
        Native.RECT d = Native.GetVirtualDesktopBounds();
        (int x, int y) = side switch
        {
            NeighborSide.Right => (d.right - 1, (d.top + d.bottom) / 2),
            NeighborSide.Left => (d.left + 1, (d.top + d.bottom) / 2),
            NeighborSide.Down => ((d.left + d.right) / 2, d.bottom - 1),
            _ => ((d.left + d.right) / 2, d.top + 1),
        };
        lock (_stateLock)
        {
            _lastHandoffMs = 0; // beat the debounce
            _suppressSide = (NeighborSide)(-1);
            TryEdgeHandoff(x, y, x, y);
            return _pendingGrantTarget != 0;
        }
    }

    /// <summary>Self-test: expire the post-handoff reclaim guard early
    /// (v2.6.2) so the guard's time-boxed nature can be asserted.</summary>
    public void SelfTestExpireReclaimGuard()
    {
        lock (_stateLock) { _reclaimGuardUntil = 0; _reclaimGuardSide = (NeighborSide)(-1); }
    }

    /// <summary>Self-test: inject a synthetic relative mouse move as if the
    /// local user moved the mouse (driven mode only).</summary>
    public void SelfTestSyntheticMove(int dx, int dy)
    {
        lock (_stateLock)
        {
            if (_lastForwardX < 0) { _lastForwardX = 0; _lastForwardY = 0; }
            OnMouseEventForward(MouseEvents.Move, 0, _lastForwardX + dx, _lastForwardY + dy);
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private void SendFocusGrant(uint targetId, int ratioX, int ratioY, int monitorIndex)
    {
        Packet p = Packet.Create(PacketType.FocusGrant, _cfg.MachineId, targetId);
        p.PA = ratioX;
        p.PB = ratioY;
        p.PData = monitorIndex; // index into the receiver's published topology; -1 = legacy
        TrySend(p, targetId);
    }

    /// <summary>v2: publish my monitor layout to one peer (on link-up).</summary>
    private void SendTopologyTo(uint peerId)
    {
        Packet p = Packet.Create(PacketType.Topology, _cfg.MachineId, peerId);
        p.TopoBlob = MonitorTopology.Encode(_myMonitors);
        TrySend(p, peerId);
    }

    /// <summary>Index (in the peer's published topology order) of the monitor
    /// their cursor should land on, or -1 when we don't know their layout yet
    /// (the receiver then falls back to legacy virtual-desktop mapping).</summary>
    private int PickLandingMonitorIndex(uint peerId, NeighborSide side, MonitorRect? fromMonitor)
    {
        if (!_peerTopology.TryGetValue(peerId, out List<MonitorRect>? peerMonos) || peerMonos.Count == 0)
            return -1;
        return MonitorTopology.PickLandingIndex(peerMonos, side, fromMonitor);
    }

    private void HandleTopology(Packet p)
    {
        List<MonitorRect> monitors = MonitorTopology.Decode(p.TopoBlob ?? Array.Empty<byte>());
        if (monitors.Count == 0) return;
        lock (_stateLock) _peerTopology[p.Src] = monitors;
        Log($"peer {p.Src} topology: {monitors.Count} monitor(s)");
    }

    private void SendFocusAck(uint toId, bool ok)
    {
        Packet p = Packet.Create(PacketType.FocusAck, _cfg.MachineId, toId);
        p.OwnerId = _cfg.MachineId;
        p.PData = ok ? 1 : 0;
        TrySend(p, toId);
    }

    private void BroadcastOwnerTook()
    {
        Packet p = Packet.Create(PacketType.OwnerTook, _cfg.MachineId, MachineIds.All);
        p.OwnerId = _cfg.MachineId;
        _mesh?.SendToAll(p);
    }

    private void SendMouse(uint target, int eventFlags, int wheelData, int dx, int dy)
    {
        Packet p = Packet.Create(PacketType.InputMouse, _cfg.MachineId, target);
        p.PEvent = (uint)eventFlags;
        p.PA = dx;
        p.PB = dy;
        p.PData = wheelData;
        TrySend(p, target);
    }

    private void TrySend(Packet p, uint target)
    {
        try
        {
            if (target == MachineIds.All)
            {
                _mesh?.SendToAll(p);
                return;
            }
            if (_mesh == null || !_mesh.SendTo(target, p))
                Log($"send {p.Type} to {target} failed (no link)");
        }
        catch (Exception ex)
        {
            Log($"send {p.Type} to {target} threw: {ex.Message}");
        }
    }

    // ---- UI-facing helpers (TrayApp) ----

    public void ToggleAllModeFromUi() => HandleToggleAllMode();

    public IReadOnlyList<NeighborStatus> GetNeighborStatuses() =>
        _mesh?.GetStatuses() ?? (IReadOnlyList<NeighborStatus>)Array.Empty<NeighborStatus>();

    public bool IsNeighborConnected(uint id) =>
        _mesh?.GetStatuses().Any(st => st.Config.MachineId == id && st.State == Net.LinkState.Connected) ?? false;

    /// <summary>Clipboard transport helpers used by ClipboardSync.</summary>
    public void BroadcastClipboard(Packet p) => _mesh?.SendToAll(p);

    /// <summary>Hash of the last peer clipboard content applied here (self-test/debug).</summary>
    public ulong ClipboardAppliedHash => _clipboard?.LastAppliedHash ?? 0;

    /// <summary>Self-test: announce `text` as a fresh clipboard change.</summary>
    public void SelfTestClipboardPush(string text) => _clipboard?.SelfTestPush(text);

    public void SendClipboard(Packet p, uint to)
    {
        try { _mesh?.SendTo(to, p); }
        catch (Exception ex) { Log($"clipboard send to {to} failed: {ex.Message}"); }
    }

    /// <summary>Human-readable status for the tray tooltip / self-test.</summary>
    public string GetStatusString()
    {
        lock (_stateLock)
        {
            if (_lockTarget != 0)
                return _lockTarget == _cfg.MachineId
                    ? "Focus LOCKED here — Ctrl+Alt+L unlocks"
                    : $"Focus locked to machine {_lockTarget}";
            if (_allMode)
                return _allHost == _cfg.MachineId ? "ALL mode (host)" : $"ALL mode (peer of {_allHost})";
            if (_controlledBy != 0) return $"Controlled by machine {_controlledBy}";
            int links = _mesh?.ReadyLinkCount ?? 0;
            return $"Free — {links} link(s) up · {_myMonitors.Count} monitor(s)";
        }
    }

    public bool IsCursorParked
    {
        get { lock (_stateLock) return _cursorParked; }
    }

    public uint ControlledBy
    {
        get { lock (_stateLock) return _controlledBy; }
    }

    /// <summary>Self-test/debug: how many monitors the peer published
    /// (0 = not known yet).</summary>
    public int PeerTopologyMonitorCount(uint peerId)
    {
        lock (_stateLock) return _peerTopology.TryGetValue(peerId, out List<MonitorRect>? l) ? l.Count : 0;
    }

    /// <summary>How many monitors this machine has (v2 topology).</summary>
    public int MyMonitorCount { get { lock (_stateLock) return _myMonitors.Count; } }

    internal static void Log(string msg)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenBorders");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "openborders.log"),
                $"{DateTime.UtcNow:O} {msg}{Environment.NewLine}");
        }
        catch { }
    }
}