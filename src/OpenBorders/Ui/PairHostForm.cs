using OpenBorders.Core;

namespace OpenBorders.Ui;

/// <summary>
/// HOST side of LAN pairing: opens the time-boxed "join window" that hands
/// the grid key to any OpenBorders machine on the network that joins while
/// it is open. Optionally rotates the key first, so the window distributes
/// the NEW key to everybody (the "key expires and re-typing everywhere
/// sucks" fix).
///
/// Trust model: the window IS the authentication — it is short-lived and
/// only starts from a physical click here. Joiners are listed live and can
/// be cut off by closing the window early.
/// </summary>
public sealed class PairHostForm : Form
{
    private readonly AppConfig _cfg;
    private readonly Session? _session;
    private PairingManager? _manager;
    private System.Windows.Forms.Timer? _tick;

    private readonly Label _lblState = new() { AutoSize = true, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };
    private readonly CheckBox _chkRotate = new() { Text = "Also ROTATE the security key (recommended — every PC gets the new key automatically)", Checked = true, AutoSize = true };
    private readonly ComboBox _cmbWindow = new();
    private readonly ListBox _lstJoins = new();
    private readonly Button _btnStart = new() { Text = "Open pairing window" };
    private readonly Button _btnClose = new() { Text = "Close window now", Enabled = false };
    private readonly Button _btnDone = new() { Text = "Done", Enabled = false };
    private readonly Label _lblHint = new()
    {
        Text = "On the OTHER PC: tray icon → “Join a PC on this network…” → pick this machine.\n" +
               "Anyone on this LAN running OpenBorders can join while the window is open —\n" +
               "close it early if someone unexpected shows up.",
        AutoSize = true, ForeColor = SystemColors.GrayText,
    };

    /// <summary>How many machines were granted so far (TrayApp reloads the
    /// session when > 0 — new neighbor entries were written).</summary>
    public int JoinedCount => _manager?.ApprovedCount ?? 0;

    public PairHostForm(AppConfig cfg, Session? session)
    {
        _cfg = cfg;
        _session = session;

        Text = "Pair new PC";
        Icon = AppIcon.Get();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(460, 330);
        StartPosition = FormStartPosition.CenterParent;

        _cmbWindow.Items.AddRange(new object[] { "60 seconds", "2 minutes", "5 minutes" });
        _cmbWindow.SelectedIndex = 1; // 2 minutes default
        _cmbWindow.DropDownStyle = ComboBoxStyle.DropDownList;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 1,
            RowCount = 8,
        };
        layout.Controls.Add(_lblState, 0, 0);
        layout.Controls.Add(_chkRotate, 0, 1);
        layout.Controls.Add(MakeRow("Window length:", _cmbWindow), 0, 2);
        layout.Controls.Add(_btnStart, 0, 3);

        var joinsLabel = new Label { Text = "Machines that joined:", AutoSize = true };
        layout.Controls.Add(joinsLabel, 0, 4);
        _lstJoins.Height = 90;
        layout.Controls.Add(_lstJoins, 0, 5);
        layout.Controls.Add(_lblHint, 0, 6);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Padding = new Padding(8) };
        buttons.Controls.Add(_btnDone);
        buttons.Controls.Add(_btnClose);
        layout.Controls.Add(buttons, 0, 7);

        Controls.Add(layout);

        _btnStart.Click += (_, _) => StartWindow();
        _btnClose.Click += (_, _) => _manager?.Stop();
        _btnDone.Click += (_, _) => Close();
        FormClosing += (_, _) => { try { _manager?.Dispose(); } catch { } try { _tick?.Dispose(); } catch { } };

        UpdateState("Ready. Press “Open pairing window” when the other PC is waiting.");
    }

    private static TableLayoutPanel MakeRow(string label, Control control)
    {
        TableLayoutPanel row = new() { AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 4, 0, 4) };
        row.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 6, 8, 0) }, 0, 0);
        control.Width = 200;
        row.Controls.Add(control, 1, 0);
        return row;
    }

    private void UpdateState(string text) => _lblState.Text = text;

    /// <summary>Marshal to the UI thread, tolerating a form that was closed
    /// while the pairing window was still running.</summary>
    private void SafeInvoke(Action action)
    {
        try
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(action);
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private int WindowSeconds() => _cmbWindow.SelectedIndex switch
    {
        0 => 60,
        2 => 300,
        _ => 120,
    };

    private void StartWindow()
    {
        bool rotate = _chkRotate.Checked;
        string key = _cfg.Key;

        if (rotate)
        {
            key = AppConfig.GenerateKey();
            _cfg.Key = key;
            _cfg.Save();
            // Tell every connected peer NOW (they save + ack + restart their
            // mesh); joiners get the same key through the window grants.
            if (_session != null) _session.RotateKeyFromUi(key);
            else Session.Log("key rotated (no session running; peers will get it via pairing)");
        }

        try
        {
            _manager = new PairingManager(_cfg);
            _manager.JoinProcessed += req => SafeInvoke(() => RefreshJoins(req));
            _manager.WindowClosed += () => SafeInvoke(OnWindowClosed);
            _manager.StartHost(key, rotate, WindowSeconds(), Session.Log);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the pairing window: {ex.Message}\n\n" +
                "(Is another pairing window already open on this machine?)",
                "Pair new PC", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        _btnStart.Enabled = false;
        _chkRotate.Enabled = false;
        _cmbWindow.Enabled = false;
        _btnClose.Enabled = true;
        _btnDone.Enabled = true;

        _tick = new System.Windows.Forms.Timer { Interval = 500 };
        _tick.Tick += (_, _) =>
        {
            if (_manager == null) return;
            TimeSpan left = _manager.WindowEndsUtc - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) { OnWindowClosed(); return; }
            UpdateState($"Pairing OPEN — {left:mm\\:ss} remaining · {JoinedCount} joined");
        };
        _tick.Start();
        UpdateState($"Pairing OPEN — {WindowSeconds()}s window · {(rotate ? "NEW key" : "current key")}");
    }

    private void RefreshJoins(PairingJoinRequest req)
    {
        _lstJoins.Items.Clear();
        foreach (PairingJoinRequest j in (_manager?.Joins ?? new List<PairingJoinRequest>()))
        {
            _lstJoins.Items.Add(j.Approved
                ? $"✓ {j.Name} ({j.Endpoint}) → machine {j.AssignedId}"
                : $"✗ {j.Name} ({j.Endpoint}): {j.Error}");
        }
    }

    private void OnWindowClosed()
    {
        try { _tick?.Stop(); } catch { }
        _btnStart.Enabled = true;
        _chkRotate.Enabled = true;
        _cmbWindow.Enabled = true;
        _btnClose.Enabled = false;
        UpdateState(JoinedCount > 0
            ? $"Window closed — {JoinedCount} machine(s) joined. Done?"
            : "Window closed — nobody joined.");
    }
}