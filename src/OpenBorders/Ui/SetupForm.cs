using System.Diagnostics;
using OpenBorders.Core;

namespace OpenBorders.Ui;

/// <summary>
/// Settings window (dark rebuild): identity + grid key + diagnostics cards.
/// Machine placement deliberately lives in the hub's matrix editor, not here —
/// this window only edits things that belong to THIS machine.
/// </summary>
public sealed class SetupForm : Form
{
    readonly AppConfig _cfg;

    TextBox _txtName = null!;
    NumericUpDown _numId = null!;
    NumericUpDown _numPort = null!;
    TextBox _txtKey = null!;
    TextBox _txtDropDir = null!;
    Button _btnShowKey = null!;
    Button _btnCopy = null!;
    CheckBox _chkClipboard = null!;
    Label _lblError = null!;
    readonly System.Windows.Forms.Timer _copyTimer = new() { Interval = 1200 };

    public SetupForm(AppConfig cfg)
    {
        _cfg = cfg;
        Text = "OpenBorders — Settings";
        Icon = AppIcon.Get();
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;
        Font = new Font("Segoe UI", 9f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 716);
        AutoScroll = true; // short working area => scroll instead of hiding buttons

        BuildUi(cfg);

        Theme.ClampToWorkingArea(this); // small/scaled screens: keep Save reachable
        _copyTimer.Tick += (_, _) => { _btnCopy.Text = "Copy"; _copyTimer.Stop(); };
    }

    private void BuildUi(AppConfig cfg)
    {
        // ---- header ----
        Controls.Add(new Label
        {
            Text = "Settings",
            ForeColor = Theme.Fg,
            Font = new Font("Segoe UI", 14f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(24, 14),
            UseMnemonic = false,
        });
        Controls.Add(new Label
        {
            Text = "Name this PC and secure the grid. Machine placement lives in the main window's matrix — drag chips there to build lines, L-shapes, whatever your desks look like.",
            ForeColor = Theme.Dim,
            Font = new Font("Segoe UI", 9f),
            Location = new Point(24, 44),
            Size = new Size(512, 34),
            UseMnemonic = false,
        });

        // ---- card 1: this PC ----
        Panel card1 = Theme.CardPanel();
        card1.Location = new Point(24, 88);
        card1.Size = new Size(512, 122);
        Controls.Add(card1);

        card1.Controls.Add(Theme.SectionTitle("This PC"));
        ((Label)card1.Controls[0]).Location = new Point(16, 12);

        card1.Controls.Add(Theme.FieldLabel("Name"));
        card1.Controls[1].Location = new Point(16, 40);
        _txtName = Theme.DarkTextBox();
        _txtName.Text = cfg.MachineName;
        _txtName.Location = new Point(64, 36);
        _txtName.Size = new Size(250, 26);
        card1.Controls.Add(_txtName);

        card1.Controls.Add(Theme.FieldLabel("Machine ID"));
        card1.Controls[3].Location = new Point(330, 40);
        _numId = Theme.DarkNumeric(1, 254, Math.Clamp(cfg.MachineId, 1, 254));
        _numId.Location = new Point(424, 36);
        _numId.Size = new Size(64, 26);
        card1.Controls.Add(_numId);

        card1.Controls.Add(Theme.FieldLabel("Grid port"));
        card1.Controls[5].Location = new Point(16, 78);
        _numPort = Theme.DarkNumeric(AppConfig.MinPort, AppConfig.MaxPort, Math.Clamp(cfg.Port, AppConfig.MinPort, AppConfig.MaxPort));
        _numPort.Location = new Point(88, 74);
        _numPort.Size = new Size(84, 26);
        card1.Controls.Add(_numPort);

        Label portHint = Theme.HintLabel("Every machine in the grid shares this port.");
        portHint.Location = new Point(188, 79);
        portHint.Size = new Size(308, 18);
        card1.Controls.Add(portHint);

        // ---- card 2: grid key ----
        Panel card2 = Theme.CardPanel();
        card2.Location = new Point(24, 222);
        card2.Size = new Size(512, 178);
        Controls.Add(card2);

        card2.Controls.Add(Theme.SectionTitle("Grid key"));
        ((Label)card2.Controls[0]).Location = new Point(16, 12);

        _txtKey = Theme.DarkTextBox(password: true);
        _txtKey.Text = cfg.Key;
        _txtKey.Location = new Point(16, 40);
        _txtKey.Size = new Size(380, 26);
        card2.Controls.Add(_txtKey);

        _btnShowKey = Theme.FlatButton("Show");
        _btnShowKey.Location = new Point(404, 39);
        _btnShowKey.Size = new Size(92, 28);
        _btnShowKey.Click += (_, _) =>
        {
            _txtKey.UseSystemPasswordChar = !_txtKey.UseSystemPasswordChar;
            _btnShowKey.Text = _txtKey.UseSystemPasswordChar ? "Show" : "Hide";
        };
        card2.Controls.Add(_btnShowKey);

        Button btnGen = Theme.FlatButton("Generate");
        btnGen.Location = new Point(16, 74);
        btnGen.Size = new Size(100, 28);
        btnGen.Click += (_, _) => _txtKey.Text = AppConfig.GenerateKey();
        card2.Controls.Add(btnGen);

        _btnCopy = Theme.FlatButton("Copy");
        _btnCopy.Location = new Point(124, 74);
        _btnCopy.Size = new Size(100, 28);
        _btnCopy.Click += (_, _) => CopyKey();
        card2.Controls.Add(_btnCopy);

        Label keyHint = Theme.HintLabel("Every machine in the grid must share this key. Rotating it (hub → Rotate key) re-keys all online machines automatically.");
        keyHint.Location = new Point(16, 110);
        keyHint.Size = new Size(480, 30);
        card2.Controls.Add(keyHint);

        _chkClipboard = new CheckBox
        {
            Text = "Share clipboard across machines",
            ForeColor = Theme.Fg,
            BackColor = Theme.Card,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true,
            Location = new Point(16, 144),
            Checked = cfg.ShareClipboard,
            UseMnemonic = false,
        };
        card2.Controls.Add(_chkClipboard);

        // ---- card 3: incoming files ----
        Panel cardDrop = Theme.CardPanel();
        cardDrop.Location = new Point(24, 412);
        cardDrop.Size = new Size(512, 96);
        Controls.Add(cardDrop);

        cardDrop.Controls.Add(Theme.SectionTitle("Incoming files"));
        ((Label)cardDrop.Controls[0]).Location = new Point(16, 12);

        Label dropHint = Theme.HintLabel("Files dropped onto a remote screen land here (empty = Downloads\\OpenBorders):");
        dropHint.Location = new Point(16, 38);
        dropHint.Size = new Size(480, 16);
        cardDrop.Controls.Add(dropHint);

        _txtDropDir = Theme.DarkTextBox();
        _txtDropDir.Text = cfg.FileDropDir ?? "";
        _txtDropDir.Location = new Point(16, 58);
        _txtDropDir.Size = new Size(340, 26);
        cardDrop.Controls.Add(_txtDropDir);

        Button btnBrowse = Theme.FlatButton("Browse…");
        btnBrowse.Location = new Point(364, 57);
        btnBrowse.Size = new Size(92, 28);
        btnBrowse.Click += (_, _) =>
        {
            using FolderBrowserDialog dlg = new();
            dlg.Description = "Choose where dropped files land";
            string cur = _txtDropDir.Text.Trim();
            if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur;
            if (dlg.ShowDialog(cardDrop) == DialogResult.OK) _txtDropDir.Text = dlg.SelectedPath;
        };
        cardDrop.Controls.Add(btnBrowse);

        // ---- card 4: diagnostics ----
        Panel card3 = Theme.CardPanel();
        card3.Location = new Point(24, 520);
        card3.Size = new Size(512, 92);
        Controls.Add(card3);

        card3.Controls.Add(Theme.SectionTitle("Diagnostics"));
        ((Label)card3.Controls[0]).Location = new Point(16, 12);

        Button btnCfg = Theme.FlatButton("Open config folder");
        btnCfg.Location = new Point(16, 42);
        btnCfg.Size = new Size(160, 28);
        btnCfg.Click += (_, _) => OpenConfigFolder();
        card3.Controls.Add(btnCfg);

        string cfgPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "OpenBorders", "config.json");
        Label diagHint = Theme.HintLabel(cfgPath + "\nOpenBorders 2.0 · grid edition — layout: lines, L-shapes, corners.");
        diagHint.Location = new Point(192, 42);
        diagHint.Size = new Size(304, 36);
        card3.Controls.Add(diagHint);

        // ---- error + action buttons ----
        _lblError = new Label
        {
            AutoSize = true,
            ForeColor = Theme.RedSoft,
            Font = new Font("Segoe UI", 8.5f),
            Location = new Point(24, 624),
            MaximumSize = new Size(512, 0),
            UseMnemonic = false,
        };
        Controls.Add(_lblError);

        Button btnCancel = Theme.FlatButton("Run in tray");
        btnCancel.Location = new Point(272, 668);
        btnCancel.Size = new Size(120, 34);
        btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        Controls.Add(btnCancel);

        Button btnSave = Theme.AccentButton("Save && connect");
        btnSave.Location = new Point(400, 668);
        btnSave.Size = new Size(136, 34);
        btnSave.Click += (_, _) => TrySave();
        Controls.Add(btnSave);

        AcceptButton = btnSave;
        CancelButton = btnCancel;
    }

    private void CopyKey()
    {
        try { Clipboard.SetText(_txtKey.Text); }
        catch { return; }
        _btnCopy.Text = "Copied ✓";
        _copyTimer.Stop();
        _copyTimer.Start();
    }

    private void OpenConfigFolder()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenBorders");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { /* best effort */ }
    }

    private void TrySave()
    {
        _lblError.Text = "";
        AppConfig candidate = new()
        {
            MachineId = (uint)_numId.Value,
            MachineName = _txtName.Text.Trim(),
            Port = (int)_numPort.Value,
            Key = _txtKey.Text.Trim(),
            ShareClipboard = _chkClipboard.Checked,
            FileDropDir = string.IsNullOrWhiteSpace(_txtDropDir.Text) ? null : _txtDropDir.Text.Trim(),
            FirstRun = false,
        };
        // The grid (neighbors + cells) is edited in the hub matrix — carry it over.
        foreach (NeighborConfig n in _cfg.Neighbors)
            candidate.Neighbors.Add(n);

        List<string> problems = candidate.Validate();
        if (problems.Count == 0 && candidate.MachineName.Length == 0)
            problems.Add("This PC needs a name.");
        if (problems.Count == 0 && candidate.Key.Trim().Length == 0)
            problems.Add("The grid key is empty — every machine must share the same key.");
        if (problems.Count > 0)
        {
            _lblError.Text = string.Join(Environment.NewLine, problems);
            return;
        }

        candidate.Save();
        DialogResult = DialogResult.OK;
        Close();
    }
}