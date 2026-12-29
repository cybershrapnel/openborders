using System.Drawing.Drawing2D;
using OpenBorders.Core;
using OpenBorders.Net;

namespace OpenBorders.Ui;

/// <summary>
/// Virtual screens viewer: pick a machine on the grid, pick one of its
/// monitors, watch it live. The peer captures that monitor and streams
/// AES-256-GCM-encrypted JPEG frames over its screen sideband port (grid
/// port + 102). The shared grid key authenticates both directions — only
/// paired machines can view, and only they can be viewed.
///
/// v1 is view-only: input passthrough into the remote machine is a later
/// phase (it needs the remote side to inject under our focus rules).
/// </summary>
public sealed class ScreenViewForm : Form
{
    readonly AppConfig _cfg;

    readonly Panel _topBar = new() { Dock = DockStyle.Top, Height = 48, BackColor = Theme.Bar };
    readonly Panel _statusBar = new() { Dock = DockStyle.Bottom, Height = 28, BackColor = Theme.Bar };
    readonly CanvasPanel _canvas = new() { Dock = DockStyle.Fill, BackColor = Theme.Bg };
    readonly ComboBox _cmbMachine = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    readonly ComboBox _cmbMonitor = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    readonly Button _btnConnect;
    readonly Button _btnFit;
    readonly Label _status = new()
    {
        AutoSize = false,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = Theme.Dim,
        Font = new Font("Segoe UI", 9f),
        Padding = new Padding(12, 0, 0, 0),
        Text = "pick a machine, then Connect",
        UseMnemonic = false,
    };
    readonly System.Windows.Forms.Timer _paintTimer = new() { Interval = 33 };

    ScreenClient? _client;
    Bitmap? _frame;
    readonly object _frameLock = new();
    bool _fit = true;
    bool _connected;
    int _frameCount;
    int _lastFpsCount;
    int _fpsTick;

    public ScreenViewForm(AppConfig cfg)
    {
        _cfg = cfg;
        Text = "Virtual screens";
        Icon = AppIcon.Get();
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;
        Font = new Font("Segoe UI", 9f);
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1000, 640);
        MinimumSize = new Size(620, 400);
        ShowInTaskbar = true;

        _btnConnect = Theme.FlatButton("Connect");
        _btnConnect.Location = new Point(284, 10);
        _btnConnect.Size = new Size(96, 28);
        _btnConnect.Click += (_, _) => DoConnect();

        _btnFit = Theme.FlatButton("Fit");
        _btnFit.Location = new Point(730, 10);
        _btnFit.Size = new Size(84, 28);
        _btnFit.Click += (_, _) =>
        {
            _fit = !_fit;
            _btnFit.Text = _fit ? "Fit" : "Actual size";
            _canvas.Invalidate();
        };

        _cmbMachine.BackColor = Theme.Input;
        _cmbMachine.ForeColor = Theme.Fg;
        _cmbMachine.Location = new Point(70, 12);
        _cmbMonitor.BackColor = Theme.Input;
        _cmbMonitor.ForeColor = Theme.Fg;
        _cmbMonitor.Location = new Point(470, 12);
        _cmbMonitor.SelectedIndexChanged += (_, _) => SwitchMonitor();

        _topBar.Controls.Add(MakeBarLabel("Machine"));
        _topBar.Controls[0].Location = new Point(12, 17);
        _topBar.Controls.Add(_cmbMachine);
        _topBar.Controls.Add(_btnConnect);
        _topBar.Controls.Add(MakeBarLabel("Monitor"));
        _topBar.Controls[3].Location = new Point(404, 17);
        _topBar.Controls.Add(_cmbMonitor);
        _topBar.Controls.Add(_btnFit);

        _canvas.Paint += PaintCanvas;

        _statusBar.Controls.Add(_status);
        Controls.Add(_canvas);
        Controls.Add(_topBar);
        Controls.Add(_statusBar);

        foreach (NeighborConfig n in _cfg.Neighbors.Where(n => n.IsConfigured))
            _cmbMachine.Items.Add(n);
        if (_cmbMachine.Items.Count > 0)
        {
            _cmbMachine.SelectedIndex = 0;
            _cmbMachine.DisplayMember = nameof(NeighborConfig.Name);
        }
        else
        {
            _btnConnect.Enabled = false;
            _status.Text = "no machines in the grid yet — pair one first";
        }

        _paintTimer.Tick += PaintTick;
        _paintTimer.Start();
        FormClosed += (_, _) => Dispose();
    }

    static Label MakeBarLabel(string text) => new()
    {
        Text = text,
        ForeColor = Theme.Dim,
        Font = new Font("Segoe UI", 9f),
        AutoSize = true,
        UseMnemonic = false,
    };

    // ---- connect / view ----

    void DoConnect()
    {
        if (_cmbMachine.SelectedItem is not NeighborConfig peer) return;
        _btnConnect.Enabled = false;
        _status.Text = $"connecting to {peer.Name} ({peer.Host})…";
        int port = ScreenServer.PortFor(peer.Port != 0 ? (int)peer.Port : _cfg.Port);
        Task.Run(() =>
        {
            try
            {
                ScreenClient cli = new(peer.Host, port, _cfg.Key);
                ScreenClient.MonitorInfo[] mons = cli.Handshake(_cfg.MachineId);
                SafeInvoke(() => OnConnected(cli, mons, peer));
            }
            catch (Exception ex)
            {
                SafeInvoke(() =>
                {
                    _status.Text = "connect failed: " + ex.Message;
                    _btnConnect.Enabled = true;
                });
            }
        });
    }

    void SafeInvoke(Action a)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(a);
        }
        catch { /* form closing */ }
    }

    void OnConnected(ScreenClient cli, ScreenClient.MonitorInfo[] mons, NeighborConfig peer)
    {
        if (_client != null) { try { _client.Dispose(); } catch { } }
        _client = cli;
        _frameCount = 0;
        _lastFpsCount = 0;
        cli.Frame += OnFrame;
        cli.Closed += reason => SafeInvoke(() =>
        {
            _status.Text = "stream ended: " + reason;
            _connected = false;
            _btnConnect.Enabled = true;
        });

        _cmbMonitor.Items.Clear();
        int primary = Array.FindIndex(mons, m => m.IsPrimary);
        for (int i = 0; i < mons.Length; i++)
        {
            ScreenClient.MonitorInfo m = mons[i];
            _cmbMonitor.Items.Add(new MonitorItem(i,
                $"Monitor {i + 1}: {m.Width}x{m.Height}" + (m.IsPrimary ? " · primary" : "")));
        }
        _cmbMonitor.DisplayMember = nameof(MonitorItem.Text);
        // Populate while _connected is still false so the SelectedChanged
        // handler stays a no-op; start the view explicitly below.
        if (_cmbMonitor.Items.Count > 0)
        {
            int sel = primary >= 0 ? primary : 0;
            _cmbMonitor.SelectedIndex = sel;
            try
            {
                cli.StartView(sel);
                _status.Text = $"streaming monitor {sel + 1}…";
            }
            catch (Exception ex)
            {
                _status.Text = "view start failed: " + ex.Message;
            }
        }
        _connected = true;

        Text = $"{peer.Name} — virtual screen";
        _btnConnect.Enabled = true;
        if (mons.Length == 0) _status.Text = "peer published no monitors";
    }

    sealed record MonitorItem(int Index, string Text);

    void SwitchMonitor()
    {
        if (!_connected || _client == null) return;
        if (_cmbMonitor.SelectedItem is not MonitorItem item) return;
        try
        {
            _client.StartView(item.Index);
            _status.Text = $"streaming monitor {item.Index + 1}…";
        }
        catch (Exception ex)
        {
            _status.Text = "switch failed: " + ex.Message;
        }
    }

    // ---- frames ----

    void OnFrame(byte[] jpeg)
    {
        try
        {
            using MemoryStream ms = new(jpeg);
            using Image decoded = Image.FromStream(ms);
            Bitmap next = new(decoded);
            lock (_frameLock)
            {
                Bitmap? old = _frame;
                _frame = next;
                old?.Dispose();
            }
            Interlocked.Increment(ref _frameCount);
        }
        catch { /* corrupt frame — skip it */ }
    }

    void PaintTick(object? sender, EventArgs e)
    {
        if (_canvas.IsHandleCreated && !IsDisposed) _canvas.Invalidate();
        if (++_fpsTick >= 30) // ~1 s at 33 ms
        {
            _fpsTick = 0;
            int fps = _frameCount - _lastFpsCount;
            _lastFpsCount = _frameCount;
            if (_connected && fps > 0)
            {
                Bitmap? b = CurrentFrame();
                _status.Text = b != null
                    ? $"{fps} fps · {b.Width}x{b.Height} · {_fitLabel()}"
                    : $"{fps} fps";
            }
        }
    }

    string _fitLabel() => _fit ? "fit" : "actual size";

    Bitmap? CurrentFrame()
    {
        lock (_frameLock) return _frame;
    }

    void PaintCanvas(object? sender, PaintEventArgs e)
    {
        Bitmap? bmp;
        lock (_frameLock) bmp = _frame;
        if (bmp == null) return;
        Rectangle dst;
        if (_fit)
        {
            float scale = Math.Min(
                (float)_canvas.ClientSize.Width / bmp.Width,
                (float)_canvas.ClientSize.Height / bmp.Height);
            int w = Math.Max(1, (int)(bmp.Width * scale));
            int h = Math.Max(1, (int)(bmp.Height * scale));
            dst = new Rectangle((_canvas.ClientSize.Width - w) / 2, (_canvas.ClientSize.Height - h) / 2, w, h);
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        }
        else
        {
            dst = new Rectangle((_canvas.ClientSize.Width - bmp.Width) / 2,
                                (_canvas.ClientSize.Height - bmp.Height) / 2,
                                bmp.Width, bmp.Height);
            e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        }
        e.Graphics.DrawImage(bmp, dst);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _paintTimer.Stop();
            try { _client?.Dispose(); } catch { }
            _client = null;
            lock (_frameLock) { _frame?.Dispose(); _frame = null; }
        }
        base.Dispose(disposing);
    }
}

/// <summary>WinForms Panel hides DoubleBuffered; a subclass can set it.</summary>
sealed class CanvasPanel : Panel
{
    public CanvasPanel() { DoubleBuffered = true; }
}