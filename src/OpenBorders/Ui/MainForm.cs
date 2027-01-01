using System.Runtime.InteropServices;
using OpenBorders.Core;
using OpenBorders.Input;
using OpenBorders.Net;
using LinkState = OpenBorders.Net.LinkState; // WinForms also has a LinkState; ours wins here

namespace OpenBorders.Ui;

/// <summary>
/// The hub window — OpenBorders' answer to MWB's main window: the matrix
/// editor (dark, real monitor layout, draggable machines) with an action bar
/// (pair / join / rotate key / settings / exit) and a live status strip.
/// Closing the window hides it to the tray — the app's whole life is the
/// tray; a real exit is the Exit button or the tray menu.
/// </summary>
public sealed class MainForm : Form
{
    static readonly Color Bg = Color.FromArgb(15, 23, 42);
    static readonly Color BarBg = Color.FromArgb(17, 24, 39);
    static readonly Color BtnFill = Color.FromArgb(30, 41, 59);
    static readonly Color BtnHover = Color.FromArgb(51, 65, 85);
    static readonly Color BtnEdge = Color.FromArgb(51, 65, 85);
    static readonly Color Fg = Color.FromArgb(226, 232, 240); // NOT "Text": that would hide Form.Text
    static readonly Color Dim = Color.FromArgb(148, 163, 184);

    readonly TrayApp _tray;
    readonly MatrixPanel _matrix;
    readonly List<MonitorRect> _monitors = new();
    readonly Label _status = new()
    {
        AutoSize = false,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleRight,
        ForeColor = Dim,
        BackColor = BarBg,
        AutoEllipsis = true,
        Font = new Font("Segoe UI", 9f),
        Padding = new Padding(0, 0, 14, 0),
        Text = "…",
    };
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    bool _reallyClose;

    public MainForm(AppConfig cfg, TrayApp tray)
    {
        _tray = tray;
        Text = "OpenBorders";
        Icon = AppIcon.Get();
        BackColor = Bg;
        Font = new Font("Segoe UI", 9f);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(960, 640);
        MinimumSize = new Size(780, 540);
        ShowInTaskbar = true;

        try { _monitors.AddRange(MonitorTopology.GetLocalMonitors()); }
        catch { /* enumeration failed: the matrix falls back to a virtual single screen */ }

        TableLayoutPanel root = new()
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Bg,
        };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));

        _matrix = new MatrixPanel { Dock = DockStyle.Fill };
        _matrix.SetMonitors(_monitors);
        _matrix.SetConfig(cfg);
        _matrix.NeighborsChanged += () => _tray.NotifyConfigChanged();
        _matrix.PairOnSide += _ => _tray.ShowPairHost();
        _matrix.FocusRequested += id => _tray.FocusMachine(id);

        // Bottom: action-button row, then a full-width status strip. The old
        // layout gave status a fixed 330 px column and let the button row
        // clip — "Exit" fell off the right edge at narrow widths or high DPI.
        // The button row now WRAPS (auto-sized row) and the strip spans the
        // full width, so no button can be cut off at any size or scaling.
        FlowLayoutPanel buttons = new()
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Padding = new Padding(12, 10, 12, 2),
            Margin = new Padding(0),
            BackColor = BarBg,
        };
        buttons.Controls.Add(MakeButton("Pair new PC…", (_, _) => _tray.ShowPairHost()));
        buttons.Controls.Add(MakeButton("Join a PC…", (_, _) => _tray.ShowPairJoin()));
        buttons.Controls.Add(MakeButton("Rotate key…", (_, _) => _tray.RotateKey()));
        buttons.Controls.Add(MakeButton("Screens…", (_, _) => _tray.ShowScreens()));
        buttons.Controls.Add(MakeButton("Settings…", (_, _) => _tray.ShowSetup()));
        buttons.Controls.Add(MakeButton("Exit", (_, _) => { _reallyClose = true; _tray.ExitApp(); }));

        root.Controls.Add(_matrix, 0, 0);
        root.Controls.Add(buttons, 0, 1);
        root.Controls.Add(_status, 0, 2);
        Controls.Add(root);

        Theme.ClampToWorkingArea(this); // small/scaled screens: never push the bar off-display

        _timer.Tick += Tick;
        _timer.Start();
        Tick(null, EventArgs.Empty);
    }

    static Button MakeButton(string text, EventHandler onClick)
    {
        Button b = new()
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(11, 5, 11, 5),
            Margin = new Padding(0, 0, 8, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = BtnFill,
            ForeColor = Fg,
            Cursor = Cursors.Hand,
            TabStop = false,
        };
        b.FlatAppearance.BorderColor = BtnEdge;
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.MouseOverBackColor = BtnHover;
        b.Click += onClick;
        return b;
    }

    void Tick(object? sender, EventArgs e)
    {
        Session? sess = _tray.Session;
        IReadOnlyList<NeighborStatus> st = sess?.GetNeighborStatuses() ?? Array.Empty<NeighborStatus>();
        _matrix.UpdateStates(st);
        int links = st.Count(x => x.State == LinkState.Connected);
        string ver = " · v" + BuildInfo.VersionShort; // always show the running build — updates are verified by eye
        _status.Text = (st.Count == 0
            ? "No neighbors yet — pair your first PC"
            : $"{links}/{st.Count} links up · {_monitors.Count} monitor{(_monitors.Count == 1 ? "" : "s")}"
                + (sess != null ? $" · {sess.GetStatusString()}" : "")) + ver;
    }

    /// <summary>Push the reloaded config in after the tray restarted the session.</summary>
    internal void SetConfig(AppConfig cfg) => _matrix.SetConfig(cfg);

    /// <summary>Real close (app is exiting) — let the form go instead of hiding.</summary>
    internal void CloseForExit()
    {
        _reallyClose = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_reallyClose)
        {
            e.Cancel = true; // hide to tray — the app lives in the tray, not the window
            Hide();
            return;
        }
        _timer.Stop();
        base.OnFormClosing(e);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Dark title bar: DWMWA_USE_IMMERSIVE_DARK_MODE is attr 20 on
        // Win11/Win10 20H1+, attr 19 on older builds. Harmless if both fail.
        foreach (int attr in new[] { 20, 19 })
        {
            int v = 1;
            if (DwmSetWindowAttribute(Handle, attr, ref v, 4) == 0) break;
        }
    }
}