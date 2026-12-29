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

    public TrayApp(AppConfig cfg)
    {
        _cfg = cfg;

        _tray = new NotifyIcon
        {
            // V1 icon: the generic application icon. Swap in a real .ico via
            // _tray.Icon = new Icon("openborders.ico") when branding matters
            // (see MODDING.md).
            Icon = SystemIcons.Application,
            Text = "OpenBorders",
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowSetup();

        _menu.Items.Add(new ToolStripLabel("OpenBorders"));
        _menu.Items.Add(new ToolStripSeparator());
        _statusItem = new ToolStripLabel("…") { Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _switchMenu = new ToolStripMenuItem("Switch focus to…");
        _menu.Items.Add(_switchMenu);
        _allModeItem = new ToolStripMenuItem("All-PC mode (input to every machine)") { Checked = false };
        _allModeItem.Click += (_, _) => _session?.ToggleAllModeFromUi();
        _menu.Items.Add(_allModeItem);
        _clipboardItem = new ToolStripMenuItem("Share clipboard") { Checked = _cfg.ShareClipboard };
        _clipboardItem.Click += (_, _) => ToggleClipboard();
        _menu.Items.Add(_clipboardItem);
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
        _menu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem setup = new("Setup…");
        setup.Click += (_, _) => ShowSetup();
        _menu.Items.Add(setup);
        ToolStripMenuItem exit = new("Exit");
        exit.Click += (_, _) => ExitApp();
        _menu.Items.Add(exit);

        _tray.ContextMenuStrip = _menu;

        _uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _uiTimer.Tick += (_, _) => RefreshTooltip();
        _uiTimer.Start();

        StartSession();
    }

    private ToolStripLabel _statusItem;
    private ToolStripMenuItem _switchMenu;
    private readonly ToolStripMenuItem _allModeItem;
    private readonly ToolStripMenuItem _clipboardItem;

    private void StartSession()
    {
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
        RebuildSwitchMenu();
        RefreshTooltip();
    }

    private void StopSession()
    {
        if (_session == null) return;
        try { _session.Stop(); } catch { }
        _session = null; // dropped wholesale; no need to unsubscribe individually
    }

    private void ShowSetup()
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

    private void ShowPairHost()
    {
        if (_showingPair) return;
        _showingPair = true;
        try
        {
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
            }
        }
        finally { _showingPair = false; }
    }

    private void ShowPairJoin()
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
            }
        }
        finally { _showingPair = false; }
    }

    private void RotateKey()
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
            ToolStripMenuItem item = new($"{n.Name} (machine {n.MachineId}, {n.Side})");
            uint id = n.MachineId;
            item.Tag = id; // RefreshTooltip matches on this for enablement
            item.Click += (_, _) => _session?.RequestFocusTo(id);
            _switchMenu.DropDownItems.Add(item);
        }
    }

    private void RefreshTooltip()
    {
        if (_exiting) return;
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
        _statusItem.Text = $"{status}  [{links}/{total} links]";
        _tray.Text = $"OpenBorders — {status}";

        // Per-neighbor switch menu enablement.
        foreach (ToolStripMenuItem top in _switchMenu.DropDownItems)
        {
            // Match by machine id embedded in the tag we set below.
            if (top.Tag is uint id)
                top.Enabled = _session?.IsNeighborConnected(id) ?? false;
        }
    }

    private void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _uiTimer.Stop();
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
            try { _uiTimer.Dispose(); } catch { }
            try { _tray.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}