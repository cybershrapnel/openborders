# OpenBorders Architecture

How the pieces fit, where threads live, and how the focus state machine works.
Read `PROTOCOL.md` first for the wire contract and `RE-FINDINGS.md` for what
the original MWB does (and why we differ in places).

## 1. Process & thread model

One process, one tray app. Five kinds of execution context:

```
┌────────────────────────── OpenBorders.exe ──────────────────────────┐
│                                                                     │
│  MAIN STA THREAD (UI)                                               │
│   Program.cs → Application.Run(TrayApp)                             │
│   • NotifyIcon + context menu, SetupForm wizard                     │
│   • owns Session; rebuilds it on config change                      │
│                                                                     │
│  MESH THREADS (one per PeerLink, background)                        │
│   Net/PeerLink.cs receive loops: read frame → decrypt → dispatch    │
│   Net/Mesh.cs: listener (accept) + dial/retry + 2s heartbeat timer  │
│   • packets are routed to Session.OnPacket                          │
│                                                                     │
│  INPUT HOOK THREADS (Windows installs LL hooks on the UI thread;    │
│   callbacks arrive on the UI thread's message pump)                 │
│   Input/InputHooks.cs: WH_MOUSE_LL + WH_KEYBOARD_LL                 │
│   • Owner mode: watch cursor for edge handoff, pass input through   │
│   • Driven mode: moves pass through; buttons+wheel forwarded        │
│                                                                     │
│  CLIPBOARD STA THREAD (Core/ClipboardSync.cs)                       │
│   • event-driven: WM_CLIPBOARDUPDATE wakes the STA thread (COM here) │
│   • drains an action queue: remote applies, self-test pushes        │
│                                                                     │
│  INJECTION (Injector.cs) — called FROM whatever thread received a   │
│   remote input packet; SendInput is thread-safe. Echo suppression   │
│   uses dwExtraInfo = "OBMK" marker, checked in the hooks.           │
└─────────────────────────────────────────────────────────────────────┘
```

Why the clipboard gets its own STA thread: `System.Windows.Forms.Clipboard`
requires STA, and tying it to the UI thread made the class untestable
headless (no `SynchronizationContext` under `Application.Run`-less tests →
posted applies silently vanished — a real bug found by the self-test). One
dedicated STA thread with its own queue works identically in every context.
It *polls* instead of using an `AddClipboardFormatListener` window because
the window approach failed to create in the headless context (RegisterClassEx
error 87) and polling has zero Win32 surface. Upgrade path documented in the
class header.

## 2. Component map

| Component | File | Responsibility |
|---|---|---|
| `Program` | `Program.cs` | entry; `--selftest`; single-instance mutex per port; first-run → wizard; else tray; best-effort firewall rules (TCP grid port + screen sideband + UDP 15201) at startup |
| `TrayApp` | `Ui/TrayApp.cs` | notify icon, menu (status, switch-to, All-mode, clipboard toggle, **focus lock** (lock-to-here / lock-to-next, state-checked), **Pair new PC / Join a PC / Rotate key / Virtual screens**, setup, exit); 1 s UI refresh; file-drop result tray balloons (queue + timer drain keeps ShowBalloonTip on the UI thread; clicking a "received" balloon opens the drop folder); rebuilds Session on config save |
| `MainForm` | `Ui/MainForm.cs` | hub window: hosts MatrixPanel + a **wrapping** action-button row + full-width status strip (no button can clip at any size/scaling); closes to tray; dark title bar via DWM |
| `SetupForm` | `Ui/SetupForm.cs` | dark settings page: this machine (name/id/port/key/clipboard/**incoming-files folder**) + **warp-zone card** (per-side band + landing mode) + **secure-desktop card** (helper install/remove, UAC desktop toggle) + diagnostics; neighbor placement lives on the matrix hub; validates via `AppConfig.Validate()` |
| `PairHostForm` | `Ui/PairHostForm.cs` | v2: opens the time-boxed pairing window (optional key rotation first), live joiner list |
| `PairJoinForm` | `Ui/PairJoinForm.cs` | v2: scan for pairing windows on the LAN, join one (installs key + neighbor slot) |
| `MatrixPanel` | `Ui/MatrixPanel.cs` | 5×3 grid hub: this PC's real monitor layout in the center cell; neighbor chips draggable to any cell (drop-on-occupied swaps); double-click = jump focus / pair there |
| `Theme` | `Ui/Theme.cs` | shared dark palette + control factories (flat buttons, dark text boxes, cards) |
| `ScreenViewForm` | `Ui/ScreenViewForm.cs` | virtual-screens viewer: machine + monitor pickers, Fit/Actual render, **keyframe/delta canvas** (dirty-rect composite, paint under the frame lock), **live stats** (fps · KB/s · RTT ms via 1 Hz ping probe), **Control toggle** (input passthrough: mouse/keyboard on the picture go to the peer), **file drop** (drag files onto the picture → ship to peer), **Audio toggle** (grid audio: plays the peer's output through a 250 ms jitter buffer, NAudio WASAPI), **Files… browser** (list + pull files from the peer's share root), local cursor hidden over the picture while Control is ON; toolbar wraps instead of clipping |
| `FileBrowserForm` | `Ui/FileBrowserForm.cs` | remote file browser dialog: peer share-root listing (name/size/modified), Refresh/Download, dark theme, non-modal, owned by the viewer |
| `MonitorCapture` | `Net/MonitorCapture.cs` | shared per-monitor capture loop (perf pass): tile-hash dedupe → skip unchanged / delta rects for partial change / keyframe for joins + full changes; viewer registry with join-keyframe guarantee; injectable capture for self-test |
| `TileDiffer` | `Net/TileDiffer.cs` | 64px tile-hash change detector: merged dirty rects, exact at tile granularity; first update / dimension change = everything dirty |
| `FrameCombiner` | `Net/FrameCombiner.cs` | viewer-side delta applier: draws dirty-rect JPEGs onto the canvas bitmap in place |
| `ScreenServer` | `Net/ScreenServer.cs` | sideband listener (grid port + 102): encrypted-hello auth gate, **shared per-monitor capture registry** (MonitorCapture per monitor — tile-hash dedupe → skip/delta/keyframe frames to all its viewers), input passthrough injection (OBMK-stamped → no handoff/re-forward; release-all on disconnect), **file-drop receiver** (reassemble chunks → size+SHA-256 check → sanitized write to Downloads\OpenBorders → ack), **ping echo** (`ob-screen-ping`, viewer RTT), **grid-audio sender** (WASAPI loopback → normalized 16-bit stereo PCM per viewer, cmd 8/9, NAudio), **file browser** (share-root listing cmd 10 + fetch-sender cmd 11 with sanitize + containment check), **secure-desktop watcher** (1 Hz Winlogon probe → StatusMessage ⚠ + tray refresh), **cmd 12 = CAD request** → Session relays to `SasClient` |
| `ScreenClient` | `Net/ScreenClient.cs` | viewer transport: handshake, view + input commands, `SendFile` (Begin/chunks/End + ack wait), 1 Hz `SendPing` RTT probe, `SendAudioStart`/`Stop` + audio header/chunk receive (`AudioFormat`/`AudioData` events), `RequestFileList`/`FetchFile` (pull side: reassemble → SHA-256 → sanitized write → ack), keyframe/delta frame parsing (`Frame`/`Delta` events) + file-ack/ping-echo/audio/fetch receive loop, `SendCad` (cmd 12) |
| `AppConfig` | `Core/AppConfig.cs` | JSON config at `%APPDATA%\OpenBorders\config.json`; key generator; validation; `.bak` kept on every save; `SavePathOverride` (self-test only — never write test configs to the real path) |
| `Session` | `Core/Session.cs` | **the brain**: focus state machine, packet dispatch, edge handoff, hotkey actions, chaining; v2: monitor topology publish/receive, monitor-aware landing, key rotation; v2.1: **focus lock** (grid-wide pin, packet 20; Ctrl+Alt+L / Ctrl+Alt+Shift+L), **warp-zone** gating + landing override, **CAD relay** to the SAS helper |
| `PairingManager` | `Core/PairingManager.cs` | v2: LAN pairing (UDP 15201) — host window, discovery, ECDH/HKDF/AES-GCM key wrap, slot assignment |
| `Mesh` | `Net/Mesh.cs` | listener + per-neighbor links, dial/retry backoff, heartbeats, dead-peer detection, routing (unicast + `All`); listener sets `ExclusiveAddressUse=false` so it can rebind during key-rotation mesh restarts |
| `PeerLink` | `Net/PeerLink.cs` | one TCP peer: framing, Hello/HelloAck key proof, encrypt/decrypt, background receive loop |
| `CryptoSession` | `Protocol/CryptoSession.cs` | PBKDF2 key, AES-256-GCM per-packet nonce (prefix‖counter), header-as-AAD |
| `Packet` | `Protocol/Packet.cs` | 24 B header (de)serialization, per-type payload fields, MouseEvents flags; v2 types 17–20 (FocusLock = 20) |
| `MonitorTopology` | `Input/MonitorTopology.cs` | v2: enumerate local monitors (DPI-unvirtualized), wire encode/decode, per-monitor normalize/denormalize, landing-monitor picker |
| `ClipboardSync` | `Core/ClipboardSync.cs` | announce→request→chunk→end; SHA-256 echo guards; STA thread with interruptible wait — event-driven via a hidden `WM_CLIPBOARDUPDATE` listener window (best-effort; falls back to the 350 ms poll, which stays as a safety net) |
| `InputHooks` | `Input/InputHooks.cs` | LL mouse+keyboard hooks; focus-mode gating; edge detection; hotkey table |
| `Injector` | `Input/Injector.cs` | byte-built SendInput buffers (x64 layout!); "OBMK" echo marker |
| `Native` | `Input/Native.cs` | P/Invoke surface + struct layouts + `IsOnSecureDesktop` (Winlogon desktop probe) |
| `SelfTest` | `SelfTest.cs` | two-session end-to-end test + steps 8–18 (see README table). **All test configs use `SavePathOverride` → temp dir** |
| `WarpZone` + `WarpZoneLogic` | `Core/WarpZone.cs` | per-edge warp band (StartPct..EndPct along the edge; outside = hard stop) + landing override (mirror / center / custom %); empty list = classic full-edge handoff |
| `SasClient` | `Core/SasClient.cs` | helper-service client over loopback TCP 15399 (`[u32 len][line]`): `SendCommand` (never throws — "ERR …" when absent), `QueryState`, `InstallElevated`/`UninstallElevated` (runas) |
| `OpenBorders.Svc` | `src/OpenBorders.Svc/` | **optional separate exe**: SYSTEM service `OpenBordersSas` — loopback TCP listener serving `CAD` (sas.dll `SendSAS`), `UACSECURE:0\|1` (`PromptOnSecureDesktop`), `STATUS`, `PING`; `--install` sets `SoftwareSASGeneration=1` + sc create/start (one UAC click) |

## 3. Focus state machine (Session)

The core concept: exactly one machine *drives* each machine's input, or none.

State per machine:

- `_controlledBy` — 0 = free (I own my input); otherwise the machine id
  driving me.
- `_allMode` / `_allHost` — ALL-mode: my input is broadcast to *everyone*
  (Ctrl×4), with one designated host.

Focus modes (`InputHooks.FocusMode`):

| Mode | When | Hook behavior |
|---|---|---|
| `Owner` | nobody drives me | pass input through; watch cursor for edge handoff; hotkeys local |
| `Driven` | `_controlledBy = X` | moves PASS THROUGH the hook (the hidden parked cursor tracks the physical mouse, so deltas stay real — suppressing moves froze every delta at zero); buttons/wheel are suppressed and forwarded to X; pushing the cursor to a desktop edge reclaims focus locally (physical-mouse override); a driver silent >10 s is reclaimed by a watchdog |
| `AllHost` | ALL-mode on (any machine) | pass input through natively AND broadcast copies to all peers |
| `AllPeer` | (legacy) | Session now reports `AllHost` for everyone in ALL mode; hooks keep AllPeer as a defensive alias |

ALL mode has **no host and no suppression** — that's MWB's semantics
(`SwitchToMultipleMode` → `DesMachineID = ID.ALL`): every machine's input
works locally and is broadcast to everyone; receivers accept it from any
peer. An earlier host-gated variant silently locked ALL-mode peers out
(their input was suppressed and dropped) and dropped key-UP events on the
"host" (stuck keys on peers) — both fixed, regression-covered by self-test
step 7. `_allHost` is tracked only to display who started the session.

**Focus lock (v2.1)** is orthogonal to the states above: while
`_lockTarget != 0` (mesh packet 20, broadcast grid-wide), edge handoffs,
chained handoffs and directed `RequestFocusTo` calls are all ignored — the
grid's input stays pinned to the lock target until it's released.
`Ctrl+Alt+L` toggles (lock-to-this-PC / unlock); `Ctrl+Alt+Shift+L` cycles
the target (self → configured neighbors, wrapping). Lock is transient (never
persisted); unlocking re-arms handoffs and leaves focus where it is.
**Warp zones** gate the same handoff paths: a configured per-side band
(StartPct..EndPct along the edge) decides *where* crossing is allowed and
can override the landing (mirror / center / custom %).

### Handoff flows

**Edge handoff** (cursor pushed off a screen edge while Owner):

```
A (owner)                        B (neighbor on that side)
   │ cursor crosses edge            │
   │ FocusGrant(to=B, landX, landY,│   PA/PB = landing ratios (0..1000)
   │          landMonitor)          │   PData = B's monitor index (v2, -1 = legacy)
   │ ─────────────────────────────▶ │
   │                                │ park-check, then:
   │                                │  inject absolute move to landing spot
   │                                │  (v2: inside the targeted monitor)
   │                                │  FocusAck(ok) ─────────────▶ A
   │ FocusAck received:             │
   │  A: _controlledBy = B          │
   │  A: park cursor (hide, center) │
   │  A: Yield ────────────────────▶ B   (B: stop treating A as target)
   │  A: OwnerTook broadcast ──────▶ all (UI/tray update everywhere)
```

If B refuses (`FocusAck(ok=false)` / `Busy`), A stays owner.

**v2 monitor-aware landing:** each side publishes its monitor layout
(`Topology` packet, PROTOCOL.md §8) on link-up. When A grants focus to B, A
computes the landing from **B's** published topology: which of B's monitors
is adjacent on that side, the cursor position normalized within the monitor
A's cursor is leaving, and the target monitor index in `FocusGrant` PData.
B lands inside that monitor — no more "one big screen" math that drops the
cursor (and stray clicks) on the wrong monitor when layouts differ.

**Hotkey handoff** — `Ctrl+Alt+F1..F4` (slots in Side order Left/Right/Up/Down)
or tray "Switch to": same FocusGrant flow, addressed to a specific neighbor
(`Session.RequestFocusTo(id)`), no edge detection involved.

**Take-back** — on the driven machine, moving the cursor back across the edge
toward the owner (or `Win+L` = TakeBackAndLock: regain focus then lock
locally) reverses the flow: `FocusGrant` back, `Yield`, `OwnerTook`.

**Chaining (relay)** — if the machine at the far edge has *its own* neighbor
beyond it (the grid is a chain/ring, not a star), the grant is relayed:
B forwards the FocusGrant toward C and parks; C lands the cursor. Implemented
via "relay parking" in `Session` (the middle machine briefly becomes both
driver and relay). MWB calls this the `nextMachine` chain — same idea.

**ALL-mode** (Ctrl×4): `OwnerAll(PData=1)` broadcast; every machine keeps
its own input working natively AND broadcasts relative deltas to all peers
(MWB's `DesMachineID = ID.ALL` semantics — no host, no suppression; the
initiator id is only shown in status). Ctrl×4 again (or `OwnerAll(PData=0)`)
exits. Input acceptance: **any key-authenticated peer's input is accepted**
(in ALL mode that's everyone's; outside it, a machine receives input only
from its declared driver — multiple simultaneous drivers = "stacked
control", last-writer-wins per event).

### Echo suppression

Injected events re-enter our own LL hooks. MWB uses a `RealData` bool; we use
`dwExtraInfo = 0x4F424D4B` ("OBMK") stamped on every injection and checked in
the hook prologue — robust across threads (a bool races when injection happens
on a mesh thread while the hook runs on the UI thread).

## 4. Networking layer

- `Mesh.Start()`: opens the listener on the grid port; for each configured
  neighbor applies the dial rule (lower id dials). Failed dials retry with
  backoff, guarded by a `_dialing` set (no double-scheduling).
- `PeerLink`: after Hello/HelloAck, a background loop reads
  `[u32 BE len][frame]`, decrypts, and raises `PacketReceived`. Any GCM
  failure ⇒ link dead ⇒ Mesh marks the peer down and reschedules the dialer.
- Heartbeats every 2 s (`Heartbeat` packet); a peer silent past the timeout
  is declared down (focus is released by the *driver* side, which notices the
  link loss and reverts to Owner — see `OnNeighborChanged`).
- Routing: `Session.TrySend` unicasts to a specific id or broadcasts to all
  live links (`MachineIds.All` semantics live in `Mesh.Route`: deliver when
  `des == me || des == All`).
- Virtual screens run on a **separate sideband listener** (`ScreenServer`,
  TCP grid port + 102) with its own AES-GCM framing (`CryptoSession`,
  per-class AADs) — video never shares the mesh link, so input-handoff
  latency is unaffected. Wire format: PROTOCOL.md §11.

## 5. Input pipeline (driven machine)

```
remote InputMouse/InputKey packet
  → mesh thread → Session.HandleInputMouse/Key
      • bit-test dispatch on MouseEvents flags (NEVER exact-match — see
        PROTOCOL.md §6; combined Move|Relative = 0x10001)
      • relative move → Injector.MoveRelative(dx,dy)
      • absolute move → map 0..65535 → own virtual screen → MoveAbsolute
      • buttons/wheel/X → Injector.LeftDown/... /Wheel/XButton
      • keys → Injector.Key(vk, scan, keyFlags)
  → SendInput with dwExtraInfo="OBMK"
  → our own LL hook sees it → marker check → pass through (no forward loop)
```

Receiver-side keyboard: the *owner* injects keys it received from the driver;
`Injector.ReleaseAll()` runs on focus changes so a held key can't get stuck
(the classic MWB bug class — we release Ctrl/Alt/Win/Shift/Lock states on
handoff).

## 6. x64 SendInput layout (Injector.cs / Native.cs)

The build is x64; the classic x86 offsets (union at 4) are WRONG here:

```
INPUT (40 bytes):  type u32 @0, pad, union @8
MOUSEINPUT: dx@8 dy@12 mouseData@16 flags@20 time@24 dwExtraInfo@32  (not 28!)
KEYBDINPUT: wVk@8 wScan@10 dwFlags@12 time@16 dwExtraInfo@24
```

Buffers are built byte-by-byte with `BinaryPrimitives` — no struct marshaling
surprises. If you ever touch these offsets, re-run self-test step 3/4 first;
they fail loudly (cursor doesn't move / no key) rather than corrupting.

## 7. Config & lifecycle

- Config: `%APPDATA%\OpenBorders\config.json` (JSON, indented; enum strings).
  The whole grid setup is one file — copy it to seed another machine, then
  change only `MachineId`/`MachineName`. (v2: you rarely need to — LAN
  pairing distributes the key and slots automatically; §9 of PROTOCOL.md.)
- Every save keeps the previous content as `config.json.bak` (cheap
  insurance; a self-test once clobbered the real config before this existed).
- Log: `%APPDATA%\OpenBorders\openborders.log` (append-only; timestamps UTC;
  logging must never throw — every call site is try/catch-wrapped).
- Single instance: mutex `OpenBorders-Grid-{port}` (per port so the
  self-test's two sessions coexist).
- First run (`FirstRun=true` or no config): wizard → save → tray.
- Config change from the wizard: TrayApp tears down the Session (Stop: Bye to
  peers, uninstall hooks, stop clipboard thread, close links) and rebuilds.