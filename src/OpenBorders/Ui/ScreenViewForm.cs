using System.Drawing.Drawing2D;
using NAudio.CoreAudioApi;
using NAudio.Wave;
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

    readonly FlowLayoutPanel _topBar = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true, // grows when buttons wrap — they can never clip
        BackColor = Theme.Bar,
        FlowDirection = FlowDirection.LeftToRight,
        WrapContents = true,
        Padding = new Padding(12, 10, 12, 8),
    };
    readonly Panel _statusBar = new() { Dock = DockStyle.Bottom, Height = 28, BackColor = Theme.Bar };
    readonly CanvasPanel _canvas = new() { Dock = DockStyle.Fill, BackColor = Theme.Bg };
    readonly ComboBox _cmbMachine = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    readonly ComboBox _cmbMonitor = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    readonly Button _btnConnect;
    readonly Button _btnFit;
    readonly Button _btnControl;
    readonly Button _btnAudio;
    readonly Button _btnFiles;
    readonly Button _btnCad;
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
    bool _controlOn;
    bool _audioOn;
    WasapiOut? _audioOut;
    BufferedWaveProvider? _audioBuf;
    readonly object _audioLock = new();
    FileBrowserForm? _fileBrowser;
    Rectangle _lastDst;   // where the current frame was drawn (input mapping)
    string _peerName = "";
    int _frameCount;
    int _lastFpsCount;
    int _fpsTick;
    long _lastBytesCount;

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
        _btnConnect.Size = new Size(96, 28);
        _btnConnect.Click += (_, _) => DoConnect();

        _btnFit = Theme.FlatButton("Fit");
        _btnFit.Size = new Size(84, 28);
        _btnFit.Click += (_, _) =>
        {
            _fit = !_fit;
            _btnFit.Text = _fit ? "Fit" : "Actual size";
            _canvas.Invalidate();
        };

        _btnControl = Theme.FlatButton("Control");
        _btnControl.Size = new Size(104, 28);
        _btnControl.Click += (_, _) => ToggleControl();

        _btnAudio = Theme.FlatButton("Audio");
        _btnAudio.Size = new Size(96, 28);
        _btnAudio.Click += (_, _) => ToggleAudio();

        _btnFiles = Theme.FlatButton("Files…");
        _btnFiles.Size = new Size(84, 28);
        _btnFiles.Click += (_, _) => OpenFileBrowser();

        _btnCad = Theme.FlatButton("CAD");
        _btnCad.Size = new Size(64, 28);
        _btnCad.Click += (_, _) => SendCadToHost();

        _cmbMachine.BackColor = Theme.Input;
        _cmbMachine.ForeColor = Theme.Fg;
        _cmbMonitor.BackColor = Theme.Input;
        _cmbMonitor.ForeColor = Theme.Fg;
        _cmbMonitor.SelectedIndexChanged += (_, _) => SwitchMonitor();

        // Flow layout (Machine / Connect / Monitor / Fit / Control) survives resizes.
        _topBar.Controls.Add(MakeBarLabel("Machine"));
        _topBar.Controls.Add(_cmbMachine);
        _topBar.Controls.Add(_btnConnect);
        _topBar.Controls.Add(MakeBarLabel("Monitor"));
        _topBar.Controls.Add(_cmbMonitor);
        _topBar.Controls.Add(_btnFit);
        _topBar.Controls.Add(_btnControl);
        _topBar.Controls.Add(_btnAudio);
        _topBar.Controls.Add(_btnFiles);
        _topBar.Controls.Add(_btnCad);

        // Control (phase 2): while enabled, mouse/keyboard on the picture are
        // forwarded to the peer and injected there.
        _canvas.MouseMove += OnCanvasMouseMove;
        _canvas.MouseDown += OnCanvasMouseDown;
        _canvas.MouseUp += OnCanvasMouseUp;
        _canvas.MouseWheel += OnCanvasWheel;
        _canvas.KeyDown += OnCanvasKeyDown;
        _canvas.KeyUp += OnCanvasKeyUp;
        Deactivate += (_, _) => ReleaseControlIfOn();

        // File-drop relay: drag files from Explorer onto the picture => they
        // ship to the machine being viewed (lands in their Downloads\OpenBorders).
        _canvas.AllowDrop = true;
        _canvas.DragEnter += OnCanvasDragEnter;
        _canvas.DragDrop += OnCanvasDragDrop;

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
        Theme.ClampToWorkingArea(this); // small/scaled screens: keep the bars on-display
        FormClosed += (_, _) => Dispose();
    }

    static Label MakeBarLabel(string text) => new()
    {
        Text = text,
        ForeColor = Theme.Dim,
        Font = new Font("Segoe UI", 9f),
        AutoSize = true,
        UseMnemonic = false,
        Margin = new Padding(3, 8, 3, 3),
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
        cli.Delta += OnDelta;
        cli.AudioFormat += hdr => StartAudioPlayback(hdr); // recv thread — lock-guarded
        cli.AudioData += FeedAudio;                        // recv thread — lock-guarded
        cli.Closed += reason => SafeInvoke(() =>
        {
            _status.Text = "stream ended: " + reason;
            _connected = false;
            _controlOn = false;
            _btnControl.Text = "Control";
            _audioOn = false;
            _btnAudio.Text = "Audio";
            _btnAudio.BackColor = Theme.CardHi;
            _btnAudio.ForeColor = Theme.Fg;
            StopAudioPlayback();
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
        _lastBytesCount = 0; // fresh client => its byte counter starts at zero
        _peerName = peer.Name;
        _controlOn = false;
        _btnControl.Text = "Control";
        _btnControl.BackColor = Theme.CardHi;
        _btnControl.ForeColor = Theme.Fg;

        Text = $"{peer.Name} — virtual screen";
        _btnConnect.Enabled = true;
        if (mons.Length == 0) _status.Text = "peer published no monitors";
        else _canvas.Focus();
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

    // ---- file-drop relay ----

    void OnCanvasDragEnter(object? s, DragEventArgs e)
    {
        // WinForms DragEventArgs: set .Effect (singular); None on anything
        // that isn't a file drop.
        e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    void OnCanvasDragDrop(object? s, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        if (_client == null || !_connected)
        {
            _status.Text = "connect to a machine first, then drop files onto its screen";
            return;
        }
        _ = Task.Run(() => SendDroppedFiles(files));
    }

    void SendDroppedFiles(string[] files)
    {
        ScreenClient? cli = _client;
        if (cli == null) return;
        int sent = 0, failed = 0;
        foreach (string f in files)
        {
            if (Directory.Exists(f)) continue; // folders: not in v1 scope
            string fname = Path.GetFileName(f);
            SafeInvoke(() => _status.Text = $"sending {fname}…");
            try
            {
                (bool ok, string detail) = cli.SendFile(f, (uint)(sent + failed));
                if (ok) sent++;
                else { failed++; SafeInvoke(() => _status.Text = $"file failed: {detail}"); }
            }
            catch (Exception ex)
            {
                failed++;
                SafeInvoke(() => _status.Text = "file failed: " + ex.Message);
            }
        }
        SafeInvoke(() => _status.Text = failed == 0
            ? $"delivered {sent} file(s) to {_peerName} — check their Downloads\\OpenBorders"
            : $"delivered {sent}, failed {failed}");
    }

    // ---- control (phase 2: input passthrough) ----

    void ToggleControl()
    {
        if (!_connected)
        {
            _status.Text = "connect first, then enable control";
            return;
        }
        _controlOn = !_controlOn;
        _btnControl.Text = _controlOn ? "Control: ON" : "Control";
        _btnControl.BackColor = _controlOn ? Theme.Green : Theme.CardHi;
        _btnControl.ForeColor = _controlOn ? Theme.Input : Theme.Fg;
        _canvas.HideCursor = _controlOn; // local pointer hides over the picture while controlling
        _status.Text = _controlOn
            ? $"control ON — mouse/keyboard go to {_peerName}; click the picture to give it focus"
            : "control off";
        if (_controlOn) _canvas.Focus();
        else ReleaseControlIfOn();
    }

    /// <summary>Don't let the peer keep holding buttons/keys we stopped using.</summary>
    void ReleaseControlIfOn()
    {
        if (!_controlOn) return;
        try { _client?.SendReleaseAll(); } catch { /* best effort */ }
    }

    // ---- grid audio ("the cable is the network": VB-Cable across the grid) ----

    void ToggleAudio()
    {
        if (!_connected)
        {
            _status.Text = "connect first, then enable audio";
            return;
        }
        _audioOn = !_audioOn;
        _btnAudio.Text = _audioOn ? "Audio: ON" : "Audio";
        _btnAudio.BackColor = _audioOn ? Theme.Green : Theme.CardHi;
        _btnAudio.ForeColor = _audioOn ? Theme.Input : Theme.Fg;
        if (_audioOn)
        {
            try { _client?.SendAudioStart(); }
            catch (Exception ex)
            {
                _status.Text = "audio start failed: " + ex.Message;
                _audioOn = false;
                _btnAudio.Text = "Audio";
                _btnAudio.BackColor = Theme.CardHi;
                _btnAudio.ForeColor = Theme.Fg;
            }
        }
        else
        {
            try { _client?.SendAudioStop(); } catch { /* best effort */ }
            StopAudioPlayback();
        }
    }

    /// <summary>First audio header of a session: [u32 rate][u16 ch][u16 bits].
    /// Builds the local playback device (16-bit PCM, shared, event-synced).
    /// Runs on the client's recv thread — everything shared is lock-guarded.</summary>
    void StartAudioPlayback(byte[] hdr)
    {
        if (!_audioOn || hdr.Length < 8) return;
        lock (_audioLock)
        {
            if (_audioOut != null) return;
            try
            {
                int rate = BitConverter.ToInt32(hdr, 0);
                int ch = Math.Max(1, (int)BitConverter.ToUInt16(hdr, 4));
                int bits = BitConverter.ToUInt16(hdr, 6);
                WaveFormat fmt = new(rate, bits, ch);
                // jitter buffer for the network leg: a hiccup drops packets,
                // never stalls the sound card
                BufferedWaveProvider bwp = new(fmt)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(250),
                    DiscardOnBufferOverflow = true,
                };
                MMDevice? outDev = AudioEndpoints.FindRender(_cfg.AudioPlaybackEndpointId);
                WasapiOut wo = outDev != null
                    ? new WasapiOut(outDev, AudioClientShareMode.Shared, true, 100)
                    : new WasapiOut(AudioClientShareMode.Shared, true, 100); // 100 ms target latency
                wo.Init(bwp);
                wo.Play();
                _audioOut = wo;
                _audioBuf = bwp;
            }
            catch (Exception ex)
            {
                Session.Log("audio playback init failed: " + ex.Message);
                SafeInvoke(() => _status.Text = "audio: playback failed — " + ex.Message);
            }
        }
    }

    void FeedAudio(byte[] pcm)
    {
        if (!_audioOn) return;
        lock (_audioLock)
        {
            try { _audioBuf?.AddSamples(pcm, 0, pcm.Length); }
            catch { /* device hiccup — drop the chunk, the stream continues */ }
        }
    }

    void StopAudioPlayback()
    {
        lock (_audioLock)
        {
            if (_audioOut == null) return;
            try { _audioOut.Stop(); } catch { }
            try { _audioOut.Dispose(); } catch { }
            _audioOut = null;
            _audioBuf = null;
        }
    }

    void SendCadToHost()
    {
        if (_client == null || !_connected) { _status.Text = "connect to a machine first"; return; }
        try
        {
            _client.SendCad();
            _status.Text = "Ctrl+Alt+Del sent — the host shows its secure desktop (host needs the SAS helper service installed)";
        }
        catch (Exception ex) { _status.Text = "CAD failed: " + ex.Message; }
    }

    /// <summary>Remote file browser: list + pull files from the connected
    /// peer's share root (its drop folder) into this machine's
    /// Downloads\OpenBorders.</summary>
    void OpenFileBrowser()
    {
        if (!_connected || _client == null)
        {
            _status.Text = "connect first, then browse files";
            return;
        }
        if (_fileBrowser != null && !_fileBrowser.IsDisposed) { _fileBrowser.Activate(); return; }
        string dest = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads", "OpenBorders");
        try { Directory.CreateDirectory(dest); } catch { /* best effort */ }
        _fileBrowser = new FileBrowserForm(_client, dest);
        _fileBrowser.FormClosed += (_, _) => _fileBrowser = null;
        _fileBrowser.Show(this);
    }

    (ushort x, ushort y) ToNormalized(Point p)
    {
        float fx = Math.Clamp((p.X - _lastDst.X) / (float)Math.Max(1, _lastDst.Width), 0f, 1f);
        float fy = Math.Clamp((p.Y - _lastDst.Y) / (float)Math.Max(1, _lastDst.Height), 0f, 1f);
        return ((ushort)(fx * 65535), (ushort)(fy * 65535));
    }

    static byte? ButtonCode(MouseButtons b) => b switch
    {
        MouseButtons.Left => (byte)0,
        MouseButtons.Right => (byte)1,
        MouseButtons.Middle => (byte)2,
        _ => null,
    };

    void OnCanvasMouseMove(object? s, MouseEventArgs e)
    {
        if (!_controlOn || _client == null || _lastDst.IsEmpty) return;
        (ushort xn, ushort yn) = ToNormalized(e.Location);
        try { _client.SendMouseMove(xn, yn); } catch { }
    }

    void OnCanvasMouseDown(object? s, MouseEventArgs e)
    {
        _canvas.Focus();
        if (!_controlOn || _client == null) return;
        byte? btn = ButtonCode(e.Button);
        if (btn != null) try { _client.SendButton(btn.Value, true); } catch { }
    }

    void OnCanvasMouseUp(object? s, MouseEventArgs e)
    {
        if (!_controlOn || _client == null) return;
        byte? btn = ButtonCode(e.Button);
        if (btn != null) try { _client.SendButton(btn.Value, false); } catch { }
    }

    void OnCanvasWheel(object? s, MouseEventArgs e)
    {
        if (!_controlOn || _client == null) return;
        try { _client.SendWheel((short)Math.Clamp(e.Delta, short.MinValue, short.MaxValue)); } catch { }
    }

    /// <summary>Navigation cluster / numpad keys need KEYEVENTF_EXTENDEDKEY
    /// (left Ctrl/Alt don't — WinForms Keys has no right-modifier split).</summary>
    static bool IsExtendedKey(Keys k) => k is Keys.Up or Keys.Down or Keys.Left or Keys.Right
        or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown or Keys.Insert or Keys.Delete
        or Keys.NumLock or Keys.Divide or Keys.Multiply or Keys.Separator or Keys.PrintScreen
        or Keys.Apps or Keys.Sleep;

    void OnCanvasKeyDown(object? s, KeyEventArgs e)
    {
        if (!_controlOn || _client == null) return;
        e.Handled = true; // the picture gets the keystroke, not the form
        try { _client.SendKey((int)e.KeyCode, (ushort)(e.KeyValue >> 16), false, IsExtendedKey(e.KeyCode)); } catch { }
    }

    void OnCanvasKeyUp(object? s, KeyEventArgs e)
    {
        if (!_controlOn || _client == null) return;
        e.Handled = true;
        try { _client.SendKey((int)e.KeyCode, (ushort)(e.KeyValue >> 16), true, IsExtendedKey(e.KeyCode)); } catch { }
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

    /// <summary>Delta frame (perf pass): draw the dirty rects onto the
    /// current canvas in place. Before the first keyframe there is nothing
    /// to composite onto — drop it; the server always keyframes joiners.</summary>
    void OnDelta(IReadOnlyList<(Rectangle Rect, byte[] Jpeg)> deltas)
    {
        try
        {
            lock (_frameLock)
            {
                if (_frame == null) return;
                FrameCombiner.Apply(_frame, deltas);
            }
            Interlocked.Increment(ref _frameCount);
        }
        catch { /* corrupt delta — a later keyframe heals the canvas */ }
    }

    void PaintTick(object? sender, EventArgs e)
    {
        if (_canvas.IsHandleCreated && !IsDisposed) _canvas.Invalidate();
        if (++_fpsTick >= 30) // ~1 s at 33 ms
        {
            _fpsTick = 0;
            // 1 Hz latency probe while connected (the peer echoes the timestamp).
            ScreenClient? cli = _client;
            if (_connected && cli != null)
            {
                try { cli.SendPing(); } catch { /* stream dying — Closed reports it */ }
            }
            int fps = _frameCount - _lastFpsCount;
            _lastFpsCount = _frameCount;
            long bytes = cli?.BytesReceived ?? 0;
            long dBytes = Math.Max(0, bytes - _lastBytesCount);
            _lastBytesCount = bytes;
            if (_connected && fps > 0)
            {
                double rtt = cli?.LastRttMs ?? -1;
                Bitmap? b = CurrentFrame();
                string stats = $"{fps} fps · {dBytes / 1024} KB/s" + (rtt >= 0 ? $" · {rtt:0} ms" : "");
                _status.Text = b != null ? $"{stats} · {b.Width}x{b.Height} · {_fitLabel()}" : stats;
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
        // The canvas bitmap is mutated in place by delta frames (perf pass),
        // so painting holds the frame lock: the paint sees an atomic state.
        lock (_frameLock)
        {
            Bitmap? bmp = _frame;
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
            _lastDst = dst;
            e.Graphics.DrawImage(bmp, dst);
        }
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

/// <summary>WinForms Panel hides DoubleBuffered; a subclass can set it. Also
/// owns cursor hiding while Control is ON: WM_SETCURSOR + SetCursor(NULL)
/// makes the local pointer vanish over the picture so it never occludes the
/// remote screen (the remote cursor in the video feed is the truth then).
/// Moving onto any other control restores the normal cursor automatically —
/// every cursor change goes through WM_SETCURSOR.</summary>
sealed class CanvasPanel : Panel
{
    public CanvasPanel() { DoubleBuffered = true; }

    /// <summary>True while the Control toggle is ON.</summary>
    public bool HideCursor;

    const int WM_SETCURSOR = 0x0020;
    const int HTCLIENT = 0x0001;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr SetCursor(IntPtr hCursor);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_SETCURSOR && HideCursor && ((int)m.WParam.ToInt64() & 0xFFFF) == HTCLIENT)
        {
            SetCursor(IntPtr.Zero); // hidden until the next WM_SETCURSOR (next mouse move)
            m.Result = (IntPtr)1;   // "cursor handled by this window"
            return;
        }
        base.WndProc(ref m);
    }
}