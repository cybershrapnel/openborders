using System.Diagnostics;
using OpenBorders.Core;
using OpenBorders.Net;

namespace OpenBorders.Ui;

/// <summary>
/// Tray application: NotifyIcon + context menu + session lifecycle.
/// Config changes (Save in SetupForm) tear the session down and rebuild it,
/// which is the simplest correct way to apply port/key/grid changes.
/// </summary>
public sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu = new();
    private readonly System.Windows.Forms.Timer _uiTimer;
    private AppConfig _cfg;
    private Session? _session;
    private bool _exiting;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _dropBalloons = new();
    // Set when a "received" balloon shows; clicking that balloon opens the
    // folder the file landed in (one-shot — cleared on click).
    private string? _pendingOpenDir;

    // ---- v2.6 swarm: resident probe watcher + scan notices ----
    private ProbeWatcher? _probeWatch;
    private ProbeNoticeForm? _probeNotice;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Ip, string Name)> _probeQueue = new();
    private readonly System.Collections.Generic.HashSet<string> _probePendingIps = new();
    private int _lastRosterGen = -1;

    public TrayApp(AppConfig cfg)
    {
        _cfg = cfg;

        _tray = new NotifyIcon
        {
            // The product icon (two monitors + crossing cursor), embedded as
            // ob.ico — see Ui/AppIcon.cs.
            Icon = AppIcon.Get(),
            Text = "OpenBorders",
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowMain();
        _tray.BalloonTipClicked += (_, _) =>
        {
            string? dir = _pendingOpenDir;
            _pendingOpenDir = null;
            if (dir == null) return;
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false });
            }
            catch { /* best effort */ }
        };

        _menu.Items.Add(new ToolStripLabel("OpenBorders"));
        _menu.Items.Add(new ToolStripSeparator());
        _statusItem = new ToolStripLabel("…") { Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem mainItem = new("Open OpenBorders");
        mainItem.Click += (_, _) => ShowMain();
        _menu.Items.Add(mainItem);
        _switchMenu = new ToolStripMenuItem("Switch focus to…");
        _menu.Items.Add(_switchMenu);
        _allModeItem = new ToolStripMenuItem("All-PC mode (input to every machine)") { Checked = false };
        _allModeItem.Click += (_, _) => _session?.ToggleAllModeFromUi();
        _menu.Items.Add(_allModeItem);
        _lockHereItem = new ToolStripMenuItem("Lock focus to this PC  (Ctrl+Alt+L)") { Checked = false };
        _lockHereItem.Click += (_, _) => _session?.ToggleFocusLockFromUi();
        _menu.Items.Add(_lockHereItem);
        _lockNextItem = new ToolStripMenuItem("Lock focus to next PC  (Ctrl+Alt+Shift+L)");
        _lockNextItem.Click += (_, _) => _session?.CycleFocusLockFromUi();
        _menu.Items.Add(_lockNextItem);
        _clipboardItem = new ToolStripMenuItem("Share clipboard") { Checked = _cfg.ShareClipboard };
        _clipboardItem.Click += (_, _) => ToggleClipboard();
        _menu.Items.Add(_clipboardItem);
        // v2.6.5 kill switch: disable THIS machine's input sharing (mouse/
        // keyboard forwarding, injection, edge handoffs) while the app, mesh,
        // agent and brain stay alive for debugging. Also toggled remotely via
        // the agent method set_input_control. Never close the app to stop a
        // misbehaving machine again.
        _controlItem = new ToolStripMenuItem("Input control (mouse/keyboard sharing)") { Checked = _cfg.InputControlEnabled };
        _controlItem.Click += (_, _) => ToggleInputControl();
        _menu.Items.Add(_controlItem);
        _menu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem pairItem = new("Pair new PC… (temporary join window)");
        pairItem.Click += (_, _) => ShowPairHost();
        _menu.Items.Add(pairItem);
        ToolStripMenuItem joinItem = new("Join a PC on this network…");
        joinItem.Click += (_, _) => ShowPairJoin();
        _menu.Items.Add(joinItem);
        ToolStripMenuItem rotateItem = new("Rotate security key…");
        rotateItem.Click += (_, _) => RotateKey();
        _menu.Items.Add(rotateItem);
        ToolStripMenuItem screensItem = new("Virtual screens…");
        screensItem.Click += (_, _) => ShowScreens();
        _menu.Items.Add(screensItem);
        _menu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem setup = new("Setup…");
        setup.Click += (_, _) => ShowSetup();
        _menu.Items.Add(setup);
        ToolStripMenuItem exit = new("Exit");
        exit.Click += (_, _) => ExitApp();
        _menu.Items.Add(exit);

        _tray.ContextMenuStrip = _menu;

        _uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _uiTimer.Tick += (_, _) => { RefreshTooltip(); DrainDropBalloons(); DrainProbeNotices(); };
        _uiTimer.Start();

        StartSession();
        ShowMain(); // the hub window is the face of the app now — show it on start
    }

    // ---- main window (matrix hub) ----

    private MainForm? _mainForm;

    internal AppConfig Config => _cfg;
    internal Session? Session => _session;

    internal void ShowMain()
    {
        if (_mainForm == null || _mainForm.IsDisposed)
        {
            // v2.6 hardening: the hub window once failed to appear while the
            // tray kept working (silent failure). Surface the error, then
            // retry once, instead of leaving the user with a dead double-click.
            try
            {
                _mainForm = new MainForm(_cfg, this);
                _mainForm.Show();
            }
            catch (Exception ex)
            {
                Session.Log("hub window failed to open: " + ex);
                _mainForm = null;
                try
                {
                    _mainForm = new MainForm(_cfg, this);
                    _mainForm.Show();
                }
                catch (Exception ex2)
                {
                    _mainForm = null;
                    try
                    {
                        MessageBox.Show(
                            "The OpenBorders hub window failed to open:\n\n" + ex2.Message +
                            "\n\n(The tray icon still works - right-click it for pairing, status, quit.)",
                            "OpenBorders", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    catch { }
                }
            }
        }
        else
        {
            if (_mainForm.WindowState == FormWindowState.Minimized)
                _mainForm.WindowState = FormWindowState.Normal;
            _mainForm.Activate();
        }
    }

    /// <summary>Push the reloaded config into the hub window after a restart.</summary>
    internal void RefreshConfig() => _mainForm?.SetConfig(_cfg);

    /// <summary>
    /// The matrix editor mutated the shared config and expects persistence:
    /// save, reload the canonical copy, restart the mesh, refresh everything.
    /// </summary>
    internal void NotifyConfigChanged()
    {
        _cfg.Save();
        _cfg = AppConfig.Load();
        _clipboardItem.Checked = _cfg.ShareClipboard;
        _controlItem.Checked = _cfg.InputControlEnabled;
        StopSession();
        StartSession();
        RebuildSwitchMenu();
        RefreshTooltip();
        RefreshConfig();
    }

    /// <summary>v2.6.5 kill switch: tray toggle for input control.</summary>
    private void ToggleInputControl()
    {
        var s = _session;
        if (s == null) return;
        bool now = !s.InputControlEnabled;
        s.SetInputControlEnabled(now); // persists, logs, releases/unparks cursor
        _controlItem.Checked = now;
        RefreshTooltip();
    }

    private ToolStripLabel _statusItem;
    private ToolStripMenuItem _switchMenu;
    private ToolStripMenuItem _lockHereItem = null!;
    private ToolStripMenuItem _lockNextItem = null!;
    private readonly ToolStripMenuItem _allModeItem;
    private readonly ToolStripMenuItem _clipboardItem;
    private readonly ToolStripMenuItem _controlItem;

    private void StartSession()
    {
        // v2.6: resident pairing-probe watcher - hears "someone is scanning"
        // broadcasts even with no pairing window open. Started once; survives
        // session rebuilds (config changes, roster adoption, pairing).
        if (_probeWatch == null && _cfg.ProbeNotify)
        {
            _probeWatch = new ProbeWatcher();
            _probeWatch.ProbeHeard += OnProbeHeard;
            _probeWatch.Start();
        }
        _session = new Session(_cfg);
        _session.SettingsToggleRequested += ShowSetup;
        _session.QuitRequested += ExitApp;
        _session.StatusChanged += RefreshTooltip;
        try
        {
            _session.Start();
        }
        catch (Exception ex)
        {
            _tray.ShowBalloonTip(5000, "OpenBorders", $"Failed to start: {ex.Message}", ToolTipIcon.Error);
            Session.Log("session start failed: " + ex);
        }
        // File-drop activity surfaces as a tray balloon (the session already
        // logs every StatusMessage; the queue + timer drain keeps
        // ShowBalloonTip on the UI thread).
        if (_session?.ScreenServer != null)
            _session.ScreenServer.StatusMessage += msg => _dropBalloons.Enqueue(msg);
        RebuildSwitchMenu();
        RefreshTooltip();
    }

    private void StopSession()
    {
        if (_session == null) return;
        try { _session.Stop(); } catch { }
        _session = null; // dropped wholesale; no need to unsubscribe individually
    }

    internal void ShowSetup()
    {
        if (_showingSetup) return;
        _showingSetup = true;
        try
        {
            using SetupForm form = new(_cfg);
            if (form.ShowDialog() == DialogResult.OK)
            {
                _cfg = AppConfig.Load(); // TrySave wrote it; reload the canonical copy
                StopSession();
                _clipboardItem.Checked = _cfg.ShareClipboard;
                StartSession();
                RefreshConfig();
            }
        }
        finally
        {
            _showingSetup = false;
        }
    }
    private bool _showingSetup;

    private void ToggleClipboard()
    {
        _cfg.ShareClipboard = _clipboardItem.Checked = !_clipboardItem.Checked;
        _cfg.Save();
        // Clipboard sync start/stop is cheap; restart the session to apply cleanly.
        StopSession();
        StartSession();
    }

    // ---- v2 pairing / key rotation ----

    private bool _showingPair;

    internal void ShowPairHost()
    {
        if (_showingPair) return;
        _showingPair = true;
        try
        {
            _probeWatch?.Pause(); // the pairing window owns UDP 15201 while open
            using PairHostForm form = new(_cfg, _session);
            form.ShowDialog();
            if (form.JoinedCount > 0)
            {
                // New neighbor entries (and possibly a new key) were written
                // — rebuild the session so the mesh dials the new machine.
                _cfg = AppConfig.Load();
                _clipboardItem.Checked = _cfg.ShareClipboard;
                StopSession();
                StartSession();
                RefreshConfig();
            }
        }
        finally { _showingPair = false; _probeWatch?.Resume(); }
    }

    // ---- v2.6 swarm: scan notices (ProbeWatcher -> ProbeNoticeForm) ----

    private void OnProbeHeard(string ip, string name)
    {
        if (_exiting) return;
        _probeQueue.Enqueue((ip, name)); // drained on the UI thread by _uiTimer
    }

    private void DrainProbeNotices()
    {
        if (_exiting) return;
        while (_probeQueue.TryDequeue(out (string Ip, string Name) pn))
        {
            if (_cfg.ProbeNotifyIgnoreIps.Contains(pn.Ip)) continue; // operator: never ask
            if (_probePendingIps.Contains(pn.Ip)) continue;          // dialog up / queued
            _probePendingIps.Add(pn.Ip);
            ShowProbeNotice(pn.Ip, pn.Name);
        }
    }

    private void ShowProbeNotice(string ip, string name)
    {
        if (_probeNotice != null && !_probeNotice.IsDisposed)
        {
            // One dialog at a time; queue the rest behind it.
            _probeQueue.Enqueue((ip, name));
            _probePendingIps.Remove(ip);
            return;
        }
        ProbeNoticeForm form = new(ip, name);
        _probeNotice = form;
        form.FormClosed += (_, _) =>
        {
            _probeNotice = null;
            HandleProbeNoticeResult(form, ip);
            DrainProbeNotices();
        };
        try { form.Show(); }
        catch
        {
            _probeNotice = null;
            _probePendingIps.Remove(ip);
        }
    }

    private void HandleProbeNoticeResult(ProbeNoticeForm form, string ip)
    {
        if (form.NeverAskThisIp)
        {
            if (!_cfg.ProbeNotifyIgnoreIps.Contains(ip))
            {
                _cfg.ProbeNotifyIgnoreIps.Add(ip);
                try { _cfg.Save(); } catch { }
            }
        }
        else if (form.OpenPairing)
        {
            ShowPairHost();
        }
    }

    internal void ShowPairJoin()
    {
        if (_showingPair) return;
        _showingPair = true;
        try
        {
            using PairJoinForm form = new(_cfg);
            if (form.ShowDialog() == DialogResult.OK)
            {
                _cfg = AppConfig.Load(); // JoinAt wrote key/id/neighbor; save happened in the form
                _clipboardItem.Checked = _cfg.ShareClipboard;
                StopSession();
                StartSession();
                RefreshConfig();
            }
        }
        finally { _showingPair = false; }
    }

    internal void RotateKey()
    {
        DialogResult dr = MessageBox.Show(
            "Generate a new security key for the whole grid?\n\n" +
            "Every PC that is currently connected switches automatically " +
            "(a few seconds of reconnect). PCs that are OFFLINE keep the old " +
            "key and will need to re-join via “Pair new PC…” afterwards.",
            "Rotate security key", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (dr != DialogResult.Yes) return;
        if (_session == null)
        {
            _cfg.Key = AppConfig.GenerateKey();
            _cfg.Save();
            return;
        }
        _session.RotateKeyFromUi();
    }

    private void RebuildSwitchMenu()
    {
        _switchMenu.DropDownItems.Clear();
        foreach (NeighborConfig n in _cfg.Neighbors.Where(n => n.IsConfigured))
        {
            ToolStripMenuItem item = new($"{n.Name} (machine {n.MachineId}, {RelLabel(n)})");
            uint id = n.MachineId;
            item.Tag = id; // RefreshTooltip matches on this for enablement
            item.Click += (_, _) => _session?.RequestFocusTo(id);
            _switchMenu.DropDownItems.Add(item);
        }
    }

    // ---- virtual screens ----
    private readonly List<ScreenViewForm> _screenForms = new();

    /// <summary>Open a virtual-screens viewer (non-modal; several allowed).</summary>
    internal void ShowScreens()
    {
        ScreenViewForm f = new(_cfg);
        f.FormClosed += (_, _) => _screenForms.Remove(f);
        _screenForms.Add(f);
        f.Show();
    }

    /// <summary>Jump focus to a machine (hub matrix: double-click a chip).</summary>
    internal void FocusMachine(uint id) => _session?.RequestFocusTo(id);

    /// <summary>Human-friendly grid position for menus ("right", "up-left", …).</summary>
    static string RelLabel(NeighborConfig n) => (n.GridX, n.GridY) switch
    {
        (0, -1) => "above",
        (0, 1) => "below",
        (-1, 0) => "left",
        (1, 0) => "right",
        (-1, -1) => "up-left",
        (1, -1) => "up-right",
        (-1, 1) => "down-left",
        (1, 1) => "down-right",
        (_, 0) => n.GridX > 0 ? "far right" : "far left",
        _ => $"cell {n.GridX},{n.GridY}",
    };

    /// <summary>Surface file-drop results as tray balloons — terminal events
    /// only, so one file = one balloon (not started + received). A "received"
    /// balloon arms the click-to-open-folder action.</summary>
    private void DrainDropBalloons()
    {
        while (_dropBalloons.TryDequeue(out string? msg))
        {
            if (msg.Contains("received") || msg.Contains("refused") || msg.Contains("rejected")
                || msg.Contains("failed") || msg.Contains("aborted"))
            {
                if (msg.Contains("received"))
                    _pendingOpenDir = _session?.ScreenServer?.EffectiveDropDir;
                try { _tray.ShowBalloonTip(4000, "OpenBorders", msg, ToolTipIcon.Info); }
                catch { /* tray gone during shutdown */ }
            }
        }
    }

    private void RefreshTooltip()
    {
        if (_exiting) return;
        // v2.6: a roster adoption rewrote the neighbor set underneath us -
        // push the fresh config into the hub window so the matrix shows the
        // unified grid immediately (chips + links), not just on next open.
        if (_session != null && _session.SwarmRosterGen != _lastRosterGen)
        {
            _lastRosterGen = _session.SwarmRosterGen;
            RefreshConfig();
        }
        string status = _session?.GetStatusString() ?? "not running";
        int links = 0, total = 0;
        if (_session != null)
        {
            foreach (NeighborStatus s in _session.GetNeighborStatuses())
            {
                total++;
                if (s.State == Net.LinkState.Connected) links++;
            }
        }
        string ver = "v" + BuildInfo.VersionShort;
        _statusItem.Text = $"{status}  [{links}/{total} links]  {ver}";
        _tray.Text = $"OpenBorders {ver} — {status}";

        // Per-neighbor switch menu enablement.
        foreach (ToolStripMenuItem top in _switchMenu.DropDownItems)
        {
            // Match by machine id embedded in the tag we set below.
            if (top.Tag is uint id)
                top.Enabled = _session?.IsNeighborConnected(id) ?? false;
        }

        // Focus-lock menu state (lock shows up in the tooltip via GetStatusString).
        uint locked = _session?.FocusLockedTo ?? 0;
        _lockHereItem.Checked = locked == _cfg.MachineId;
        _lockHereItem.Text = locked == _cfg.MachineId
            ? "Unlock focus  (Ctrl+Alt+L)"
            : "Lock focus to this PC  (Ctrl+Alt+L)";
        _lockNextItem.Enabled = _cfg.Neighbors.Any(n => n.IsConfigured);
    }

    internal void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _uiTimer.Stop();
        try { _mainForm?.CloseForExit(); } catch { }
        StopSession();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _exiting = true;
            try { _mainForm?.Dispose(); } catch { }
            try { _uiTimer.Dispose(); } catch { }
            try { _probeWatch?.Dispose(); } catch { }
            try { _tray.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}