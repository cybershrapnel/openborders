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
    readonly ComboBox _cmbAudioCapture = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly ComboBox _cmbAudioPlayback = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly List<string> _audioCaptureIds = new();
    readonly List<string> _audioPlaybackIds = new();

    TextBox _txtName = null!;
    NumericUpDown _numId = null!;
    NumericUpDown _numPort = null!;
    TextBox _txtKey = null!;
    TextBox _txtDropDir = null!;
    Button _btnShowKey = null!;
    Button _btnCopy = null!;
    CheckBox _chkClipboard = null!;
    Label _lblError = null!;
    CheckBox _chkUacNormal = null!;
    Label _lblSvcStatus = null!;
    bool _uacReady;
    readonly List<(NeighborSide Side, WarpRow Row)> _warpRows = new();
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
        ClientSize = new Size(560, 1726);
        AutoScroll = true; // short working area => scroll instead of hiding buttons

        BuildUi(cfg);

        Shown += (_, _) => RefreshSecureStatus();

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

        // ---- card: warp zones (v2.1) ----
        Panel cardWarp = Theme.CardPanel();
        cardWarp.Location = new Point(24, 520);
        cardWarp.Size = new Size(512, 226);
        Controls.Add(cardWarp);

        cardWarp.Controls.Add(Theme.SectionTitle("Warp zones"));
        ((Label)cardWarp.Controls[0]).Location = new Point(16, 12);

        Label warpHint = Theme.HintLabel("Let the cursor cross an edge only inside a band — outside the band the edge is a hard stop. Landing can mirror the cursor, center on the target, or aim at a custom point.");
        warpHint.Location = new Point(16, 34);
        warpHint.Size = new Size(480, 28);
        cardWarp.Controls.Add(warpHint);

        Label colEdge = Theme.HintLabel("Edge");
        colEdge.Location = new Point(16, 64);
        cardWarp.Controls.Add(colEdge);
        Label colBand = Theme.HintLabel("Band  from → to  (% along edge)");
        colBand.Location = new Point(86, 64);
        cardWarp.Controls.Add(colBand);
        Label colDest = Theme.HintLabel("Landing");
        colDest.Location = new Point(252, 64);
        cardWarp.Controls.Add(colDest);
        Label colAim = Theme.HintLabel("Aim  X%   Y%");
        colAim.Location = new Point(368, 64);
        cardWarp.Controls.Add(colAim);

        (NeighborSide side, string label)[] sides =
        {
            (NeighborSide.Right, "Right"),
            (NeighborSide.Left, "Left"),
            (NeighborSide.Down, "Down"),
            (NeighborSide.Up, "Up"),
        };
        int rowY = 82;
        foreach ((NeighborSide side, string label) in sides)
        {
            WarpZone? z = cfg.WarpZones.Find(zz => zz.Side == side);
            WarpRow row = new();

            row.Enable = new CheckBox
            {
                Text = label,
                ForeColor = Theme.Fg,
                BackColor = Theme.Card,
                Font = new Font("Segoe UI", 9f),
                AutoSize = true,
                Location = new Point(16, rowY),
                Checked = z?.Enabled ?? false,
                UseMnemonic = false,
            };
            cardWarp.Controls.Add(row.Enable);

            row.From = Theme.DarkNumeric(0, 100, z?.StartPct ?? 25);
            row.From.Location = new Point(86, rowY - 3);
            row.From.Size = new Size(56, 26);
            cardWarp.Controls.Add(row.From);

            Label arrow = new() { Text = "→", ForeColor = Theme.Dim, AutoSize = true, Location = new Point(146, rowY + 1), UseMnemonic = false };
            cardWarp.Controls.Add(arrow);

            row.To = Theme.DarkNumeric(0, 100, z?.EndPct ?? 75);
            row.To.Location = new Point(162, rowY - 3);
            row.To.Size = new Size(56, 26);
            cardWarp.Controls.Add(row.To);

            row.Dest = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Theme.Input,
                ForeColor = Theme.Fg,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.5f),
                Location = new Point(226, rowY - 2),
                Size = new Size(110, 26),
            };
            row.Dest.Items.AddRange(new object[] { "Mirror", "Center", "Custom %" });
            row.Dest.SelectedIndex = Math.Clamp(z?.DestMode ?? 0, 0, 2);
            cardWarp.Controls.Add(row.Dest);

            row.X = Theme.DarkNumeric(0, 100, z?.DestXPct ?? 50);
            row.X.Location = new Point(344, rowY - 3);
            row.X.Size = new Size(52, 26);
            cardWarp.Controls.Add(row.X);

            row.Y = Theme.DarkNumeric(0, 100, z?.DestYPct ?? 50);
            row.Y.Location = new Point(402, rowY - 3);
            row.Y.Size = new Size(52, 26);
            cardWarp.Controls.Add(row.Y);

            _warpRows.Add((side, row));
            rowY += 30;
        }

        Label warpFoot = Theme.HintLabel("Zones are per-edge on THIS machine; which neighbor an edge reaches is decided by the grid layout (hub matrix).");
        warpFoot.Location = new Point(16, 202);
        warpFoot.Size = new Size(480, 16);
        cardWarp.Controls.Add(warpFoot);

        // ---- card: secure desktop (SAS / UAC helper) ----
        Panel cardSec = Theme.CardPanel();
        cardSec.Location = new Point(24, 758);
        cardSec.Size = new Size(512, 170);
        Controls.Add(cardSec);

        cardSec.Controls.Add(Theme.SectionTitle("Secure desktop — SAS / UAC helper"));
        ((Label)cardSec.Controls[0]).Location = new Point(16, 12);

        _lblSvcStatus = Theme.HintLabel("helper service: checking…");
        _lblSvcStatus.Location = new Point(16, 38);
        _lblSvcStatus.Size = new Size(480, 18);
        cardSec.Controls.Add(_lblSvcStatus);

        Button btnSvcInstall = Theme.FlatButton("Install helper service…");
        btnSvcInstall.Location = new Point(16, 62);
        btnSvcInstall.Size = new Size(170, 28);
        btnSvcInstall.Click += (_, _) =>
        {
            _lblSvcStatus.Text = SasClient.InstallElevated();
            RecheckServiceLater();
        };
        cardSec.Controls.Add(btnSvcInstall);

        Button btnSvcRemove = Theme.FlatButton("Remove");
        btnSvcRemove.Location = new Point(194, 62);
        btnSvcRemove.Size = new Size(90, 28);
        btnSvcRemove.Click += (_, _) =>
        {
            _lblSvcStatus.Text = SasClient.UninstallElevated();
            RecheckServiceLater();
        };
        cardSec.Controls.Add(btnSvcRemove);

        _chkUacNormal = new CheckBox
        {
            Text = "Show UAC prompts on the normal desktop (remote-clickable)",
            ForeColor = Theme.Fg,
            BackColor = Theme.Card,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true,
            Location = new Point(16, 98),
            Checked = true,
            UseMnemonic = false,
        };
        _chkUacNormal.CheckedChanged += (_, _) =>
        {
            if (!_uacReady) return;
            string resp = SasClient.SendCommand(_chkUacNormal.Checked ? "UACSECURE:0" : "UACSECURE:1");
            _lblSvcStatus.Text = resp.StartsWith("OK")
                ? (_chkUacNormal.Checked
                    ? "UAC prompts now render on the normal desktop"
                    : "UAC prompts are back on the secure desktop")
                : "helper unreachable — " + resp;
        };
        cardSec.Controls.Add(_chkUacNormal);

        Label secHint = Theme.HintLabel("The viewer's CAD button (Ctrl+Alt+Del on the host) also needs this helper installed ON THE HOST. Windows only honors SendSAS from a service process, so installing runs elevated once.");
        secHint.Location = new Point(16, 126);
        secHint.Size = new Size(480, 32);
        cardSec.Controls.Add(secHint);

        // ---- card 4: diagnostics ----
        Panel card3 = Theme.CardPanel();
        card3.Location = new Point(24, 940);
        card3.Size = new Size(512, 140);
        Controls.Add(card3);

        card3.Controls.Add(Theme.SectionTitle("Grid audio & diagnostics"));
        ((Label)card3.Controls[0]).Location = new Point(16, 12);

        Button btnCfg = Theme.FlatButton("Open config folder");
        btnCfg.Location = new Point(352, 8);
        btnCfg.Size = new Size(144, 24);
        btnCfg.Click += (_, _) => OpenConfigFolder();
        card3.Controls.Add(btnCfg);

        // Endpoint selection — the hook the signed virtual-audio-cable driver
        // plugs into: once installed, its speaker endpoint shows up here and can
        // be pinned as the grid-audio source (host) / destination (viewer).
        Label lblAudioCap = Theme.FieldLabel("Stream my output from");
        lblAudioCap.Location = new Point(16, 44);
        card3.Controls.Add(lblAudioCap);
        StyleEndpointCombo(_cmbAudioCapture);
        _cmbAudioCapture.Location = new Point(192, 40);
        _cmbAudioCapture.Size = new Size(304, 26);
        FillEndpointCombo(_cmbAudioCapture, _audioCaptureIds, _cfg.AudioCaptureEndpointId);
        card3.Controls.Add(_cmbAudioCapture);

        Label lblAudioPlay = Theme.FieldLabel("Play grid audio to");
        lblAudioPlay.Location = new Point(16, 76);
        card3.Controls.Add(lblAudioPlay);
        StyleEndpointCombo(_cmbAudioPlayback);
        _cmbAudioPlayback.Location = new Point(192, 72);
        _cmbAudioPlayback.Size = new Size(304, 26);
        FillEndpointCombo(_cmbAudioPlayback, _audioPlaybackIds, _cfg.AudioPlaybackEndpointId);
        card3.Controls.Add(_cmbAudioPlayback);

        Label audioHint = Theme.HintLabel("Pin the OpenBorders virtual cable here once its driver is installed; \"System default\" follows the OS. Config lives in %APPDATA%\\OpenBorders.");
        audioHint.Location = new Point(16, 104);
        audioHint.Size = new Size(480, 32);
        card3.Controls.Add(audioHint);

        // ---- card 5: virtual monitors (M5 frame export) ----
        Panel card4 = Theme.CardPanel();
        card4.Location = new Point(24, 1092);
        card4.Size = new Size(512, 84);
        Controls.Add(card4);

        card4.Controls.Add(Theme.SectionTitle("Virtual monitors (beta)"));
        ((Label)card4.Controls[0]).Location = new Point(16, 12);

        _chkVirtualMon = new CheckBox
        {
            Text = "Stream MttVDD exported frames as virtual monitors",
            ForeColor = Theme.Fg,
            BackColor = Theme.Card,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true,
            Location = new Point(16, 40),
            Checked = cfg.VirtualMonitorsEnabled,
            UseMnemonic = false,
        };
        card4.Controls.Add(_chkVirtualMon);

        _lblVirtualStatus = Theme.HintLabel("Probing for exported frames...");
        _lblVirtualStatus.Location = new Point(16, 62);
        _lblVirtualStatus.Size = new Size(480, 16);
        card4.Controls.Add(_lblVirtualStatus);
        ProbeVirtualMonitors();

        // ---- card 6: agent mode (debug) — token-auth control endpoint ----
        Panel card5 = Theme.CardPanel();
        card5.Location = new Point(24, 1188);
        card5.Size = new Size(512, 206);
        Controls.Add(card5);

        card5.Controls.Add(Theme.SectionTitle("Agent mode (debug)"));
        ((Label)card5.Controls[0]).Location = new Point(16, 12);

        _chkAgent = new CheckBox
        {
            Text = "Allow AI agent / obctl control of this PC (token auth, audit-logged)",
            ForeColor = Theme.Fg,
            BackColor = Theme.Card,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true,
            Location = new Point(16, 40),
            Checked = cfg.AgentModeEnabled,
            UseMnemonic = false,
        };
        card5.Controls.Add(_chkAgent);

        card5.Controls.Add(Theme.FieldLabel("Token"));
        ((Label)card5.Controls[2]).Location = new Point(16, 66);
        _txtAgentToken = new TextBox
        {
            Location = new Point(70, 63),
            Size = new Size(330, 23),
            Text = cfg.AgentToken,
            Font = new Font("Consolas", 8.5f),
        };
        card5.Controls.Add(_txtAgentToken);
        Button btnNewToken = Theme.FlatButton("New");
        btnNewToken.Location = new Point(408, 62);
        btnNewToken.Size = new Size(60, 25);
        btnNewToken.Click += (_, _) =>
            _txtAgentToken.Text = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        card5.Controls.Add(btnNewToken);

        card5.Controls.Add(Theme.FieldLabel("Port"));
        ((Label)card5.Controls[5]).Location = new Point(16, 96);
        _numAgentPort = new NumericUpDown
        {
            Location = new Point(70, 93),
            Size = new Size(90, 23),
            Minimum = 1,
            Maximum = 65535,
            Value = Math.Clamp(cfg.AgentPort <= 0 ? 15411 : cfg.AgentPort, 1, 65535),
        };
        card5.Controls.Add(_numAgentPort);

        card5.Controls.Add(Theme.FieldLabel("Bind IP (optional)"));
        ((Label)card5.Controls[7]).Location = new Point(180, 96);
        _txtAgentBind = new TextBox
        {
            Location = new Point(300, 93),
            Size = new Size(168, 23),
            Text = cfg.AgentBind ?? "",
        };
        card5.Controls.Add(_txtAgentBind);

        _chkAgentLive = new CheckBox
        {
            Text = "Live control (off = dry-run: actions are logged, never injected)",
            ForeColor = Theme.Fg,
            BackColor = Theme.Card,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true,
            Location = new Point(16, 120),
            Checked = !cfg.AgentDryRun,
            UseMnemonic = false,
        };
        card5.Controls.Add(_chkAgentLive);

        _chkAgentShare = new CheckBox
        {
            Text = "Share my agent token with grid peers (a peer's brain can then drive this PC)",
            ForeColor = Theme.Fg,
            BackColor = Theme.Card,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true,
            Location = new Point(16, 148),
            Checked = cfg.AgentShareWithGrid,
            UseMnemonic = false,
        };
        card5.Controls.Add(_chkAgentShare);

        _lblAgentStatus = Theme.HintLabel(
            cfg.AgentModeEnabled
                ? "Endpoint starts with the session after Save. Audit log: agent-audit.log beside config.json."
                : "Off. Enabling exposes screen/input/shell control on the LAN to token holders - keep the token secret.");
        _lblAgentStatus.Location = new Point(16, 176);
        _lblAgentStatus.Size = new Size(480, 20);
        card5.Controls.Add(_lblAgentStatus);

        // ---- card 7: brain mode (freefall variant) — grid orchestrator ----
        Panel card6 = Theme.CardPanel();
        card6.Location = new Point(24, 1406);
        card6.Size = new Size(512, 214);
        Controls.Add(card6);

        card6.Controls.Add(Theme.SectionTitle("Brain (freefall variant)"));
        ((Label)card6.Controls[0]).Location = new Point(16, 12);

        _chkBrain = new CheckBox
        {
            Text = "Host the grid brain on this PC (operator -> brain -> peer agents)",
            ForeColor = Theme.Fg,
            BackColor = Theme.Card,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true,
            Location = new Point(16, 40),
            Checked = cfg.BrainModeEnabled,
            UseMnemonic = false,
        };
        card6.Controls.Add(_chkBrain);

        card6.Controls.Add(Theme.FieldLabel("Token"));
        ((Label)card6.Controls[2]).Location = new Point(16, 66);
        _txtBrainToken = new TextBox
        {
            Location = new Point(70, 63),
            Size = new Size(330, 23),
            Text = cfg.BrainToken,
            Font = new Font("Consolas", 8.5f),
        };
        card6.Controls.Add(_txtBrainToken);
        Button btnNewBrainToken = Theme.FlatButton("New");
        btnNewBrainToken.Location = new Point(408, 62);
        btnNewBrainToken.Size = new Size(60, 25);
        btnNewBrainToken.Click += (_, _) =>
            _txtBrainToken.Text = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        card6.Controls.Add(btnNewBrainToken);

        card6.Controls.Add(Theme.FieldLabel("Port"));
        ((Label)card6.Controls[5]).Location = new Point(16, 96);
        _numBrainPort = new NumericUpDown
        {
            Location = new Point(70, 93),
            Size = new Size(90, 23),
            Minimum = 1,
            Maximum = 65535,
            Value = Math.Clamp(cfg.BrainPort <= 0 ? 15412 : cfg.BrainPort, 1, 65535),
        };
        card6.Controls.Add(_numBrainPort);

        card6.Controls.Add(Theme.FieldLabel("Bind IP"));
        ((Label)card6.Controls[7]).Location = new Point(180, 96);
        _txtBrainBind = new TextBox
        {
            Location = new Point(300, 93),
            Size = new Size(168, 23),
            Text = cfg.BrainBind,
        };
        card6.Controls.Add(_txtBrainBind);

        _lblBrainStatus = Theme.HintLabel(
            "Loopback bind by default - the brain can drive the whole grid, so LAN exposure is deliberate. " +
            "Dry-run default: gated actions are planned, not routed, unless the call sets live:true. " +
            "Audit log: brain-audit.log beside config.json.");
        _lblBrainStatus.Location = new Point(16, 124);
        _lblBrainStatus.Size = new Size(480, 44);
        card6.Controls.Add(_lblBrainStatus);

        _chkSwarmSync = new CheckBox
        {
            Text = "Sync my layout with the swarm master (off = dev mode: keep my local layout)",
            ForeColor = Theme.Fg,
            BackColor = Theme.Card,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true,
            Location = new Point(16, 172),
            Checked = cfg.SwarmLayoutSync,
            UseMnemonic = false,
        };
        card6.Controls.Add(_chkSwarmSync);

        // ---- error + action buttons ----
        _lblError = new Label
        {
            AutoSize = true,
            ForeColor = Theme.RedSoft,
            Font = new Font("Segoe UI", 8.5f),
            Location = new Point(24, 1634),
            MaximumSize = new Size(512, 0),
            UseMnemonic = false,
        };
        Controls.Add(_lblError);

        Button btnCancel = Theme.FlatButton("Run in tray");
        btnCancel.Location = new Point(272, 1678);
        btnCancel.Size = new Size(120, 34);
        btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        Controls.Add(btnCancel);

        Button btnSave = Theme.AccentButton("Save && connect");
        btnSave.Location = new Point(400, 1678);
        btnSave.Size = new Size(136, 34);
        btnSave.Click += (_, _) => TrySave();
        Controls.Add(btnSave);

        AcceptButton = btnSave;
        CancelButton = btnCancel;
    }

    /// <summary>One warp-zone row in the settings card.</summary>
    sealed class WarpRow
    {
        public CheckBox Enable = null!;
        public NumericUpDown From = null!, To = null!, X = null!, Y = null!;
        public ComboBox Dest = null!;

        public WarpZone ToZone(NeighborSide side) => new()
        {
            Side = side,
            Enabled = Enable.Checked,
            StartPct = (int)From.Value,
            EndPct = (int)To.Value,
            DestMode = Dest.SelectedIndex,
            DestXPct = (int)X.Value,
            DestYPct = (int)Y.Value,
        };
    }

    void RefreshSecureStatus()
    {
        (bool installed, bool running, string detail) = SasClient.QueryState();
        if (IsDisposed) return;
        _lblSvcStatus.Text = $"helper service: {detail}";
        _lblSvcStatus.ForeColor = running ? Theme.Green : installed ? Theme.Amber : Theme.Dim;
        if (!installed || !running) { _uacReady = false; return; }
        _ = Task.Run(() =>
        {
            string st = SasClient.SendCommand("STATUS");
            int uac = ParseField(st, "uac", 1);
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed) return;
                    _uacReady = false;
                    _chkUacNormal.Checked = uac == 0;
                    _uacReady = true;
                    _lblSvcStatus.Text = $"helper service: {detail} · UAC on {(uac == 0 ? "normal" : "secure")} desktop";
                });
            }
            catch { /* form closed mid-query */ }
        });
    }

    void RecheckServiceLater()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(3500);
            if (!IsDisposed)
                try { BeginInvoke(RefreshSecureStatus); } catch { }
        });
    }

    static int ParseField(string s, string field, int def)
    {
        int i = s.IndexOf(field + "=", StringComparison.Ordinal);
        if (i < 0) return def;
        int j = i + field.Length + 1;
        int k = j;
        while (k < s.Length && (char.IsDigit(s[k]) || s[k] == '-')) k++;
        return int.TryParse(s.AsSpan(j, k - j), out int v) ? v : def;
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

    static void StyleEndpointCombo(ComboBox cmb)
    {
        cmb.DropDownStyle = ComboBoxStyle.DropDownList;
        cmb.BackColor = Theme.Input;
        cmb.ForeColor = Theme.Fg;
        cmb.FlatStyle = FlatStyle.Flat;
        cmb.Font = new Font("Segoe UI", 8.5f);
    }

    void FillEndpointCombo(ComboBox cmb, List<string> ids, string savedId)
    {
        cmb.Items.Clear();
        ids.Clear();
        ids.Add(""); // "System default" — follows the OS default render endpoint
        cmb.Items.Add("System default");
        try
        {
            foreach (AudioEndpoints.EndpointInfo e in AudioEndpoints.ListRender())
            {
                ids.Add(e.Id);
                string tag = e.IsDefault ? " (default)" : AudioEndpoints.LooksVirtual(e.FriendlyName) ? " (virtual)" : "";
                cmb.Items.Add(e.FriendlyName + tag);
            }
        }
        catch { /* no audio endpoints — keep the default entry only */ }
        int sel = ids.IndexOf(savedId);
        cmb.SelectedIndex = sel >= 0 ? sel : 0;
    }

    static string SelectedEndpointId(List<string> ids, ComboBox cmb)
        => cmb.SelectedIndex >= 0 && cmb.SelectedIndex < ids.Count ? ids[cmb.SelectedIndex] : "";

    CheckBox _chkVirtualMon = null!;
    Label _lblVirtualStatus = null!;
    CheckBox _chkAgent = null!;
    TextBox _txtAgentToken = null!;
    TextBox _txtAgentBind = null!;
    NumericUpDown _numAgentPort = null!;
    CheckBox _chkAgentLive = null!;
    CheckBox _chkAgentShare = null!;
    Label _lblAgentStatus = null!;
    CheckBox _chkBrain = null!;
    CheckBox _chkSwarmSync = null!;
    TextBox _txtBrainToken = null!;
    TextBox _txtBrainBind = null!;
    NumericUpDown _numBrainPort = null!;
    Label _lblBrainStatus = null!;

    /// <summary>One-shot probe: how many MttVDD export instances are live
    /// (shown on the virtual-monitors card).</summary>
    void ProbeVirtualMonitors()
    {
        try
        {
            using FrameExportReader reader = new();
            reader.EnsureStarted();
            List<(int Index, int Width, int Height, long Frames)> det = reader.DetectedMonitors();
            _lblVirtualStatus.Text = det.Count == 0
                ? "No exported frames yet - install the display driver, enable OpenBordersExport, and show something on the virtual monitor."
                : string.Join("   ", det.ConvertAll(d => $"#{d.Index}: {d.Width}x{d.Height} ({d.Frames} frames)"));
        }
        catch (Exception ex)
        {
            _lblVirtualStatus.Text = "Probe failed: " + ex.Message;
        }
    }

    private void TrySave()
    {
        _lblError.Text = "";
        // Agent token: generate on first enable so the endpoint is never
        // auth-open (AgentServer also fails closed on an empty token).
        string agentToken = _txtAgentToken.Text.Trim();
        if (_chkAgent.Checked && agentToken.Length == 0)
            agentToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        // Brain token: generate on first enable (BrainServer fails closed on an
        // empty token and refuses to start).
        string brainToken = _txtBrainToken.Text.Trim();
        if (_chkBrain.Checked && brainToken.Length == 0)
            brainToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        AppConfig candidate = new()
        {
            MachineId = (uint)_numId.Value,
            MachineName = _txtName.Text.Trim(),
            Port = (int)_numPort.Value,
            Key = _txtKey.Text.Trim(),
            ShareClipboard = _chkClipboard.Checked,
            AudioCaptureEndpointId = SelectedEndpointId(_audioCaptureIds, _cmbAudioCapture),
            AudioPlaybackEndpointId = SelectedEndpointId(_audioPlaybackIds, _cmbAudioPlayback),
            VirtualMonitorsEnabled = _chkVirtualMon.Checked,
            AgentModeEnabled = _chkAgent.Checked,
            AgentPort = (int)_numAgentPort.Value,
            AgentToken = agentToken,
            AgentBind = string.IsNullOrWhiteSpace(_txtAgentBind.Text) ? null : _txtAgentBind.Text.Trim(),
            AgentDryRun = !_chkAgentLive.Checked,
            AgentShareWithGrid = _chkAgentShare.Checked,
            BrainModeEnabled = _chkBrain.Checked,
            BrainPort = (int)_numBrainPort.Value,
            BrainToken = brainToken,
            BrainBind = string.IsNullOrWhiteSpace(_txtBrainBind.Text) ? "127.0.0.1" : _txtBrainBind.Text.Trim(),
            SwarmLayoutSync = _chkSwarmSync.Checked,
            // Probe-notice settings are not edited here - carry them over or a
            // settings save would reset them to defaults.
            ProbeNotify = _cfg.ProbeNotify,
            ProbeNotifyIgnoreIps = new List<string>(_cfg.ProbeNotifyIgnoreIps),
            // v2.6.10: absolute-layout own cell + kill switch + static peers are
            // not edited here - carry them over or a settings save would reset
            // own-cell to (0,0) (validation then rejects the master's legit
            // (0,0) cell: "ripper sits on this machine's own cell"), silently
            // re-enable input control, and drop the brain's static peer list.
            SelfGridX = _cfg.SelfGridX,
            SelfGridY = _cfg.SelfGridY,
            InputControlEnabled = _cfg.InputControlEnabled,
            StaticPeerAgents = new List<StaticPeerAgent>(_cfg.StaticPeerAgents),
            FileDropDir = string.IsNullOrWhiteSpace(_txtDropDir.Text) ? null : _txtDropDir.Text.Trim(),
            FirstRun = false,
        };
        // The grid (neighbors + cells) is edited in the hub matrix — carry it over.
        foreach (NeighborConfig n in _cfg.Neighbors)
            candidate.Neighbors.Add(n);

        // Warp zones are edited right here — write the UI rows into the candidate.
        foreach ((NeighborSide side, WarpRow row) in _warpRows)
            candidate.WarpZones.Add(row.ToZone(side));

        List<string> problems = candidate.Validate();
        if (problems.Count == 0 && candidate.MachineName.Length == 0)
            problems.Add("This PC needs a name.");
        if (problems.Count == 0 && candidate.Key.Trim().Length == 0)
            problems.Add("The grid key is empty — every machine must share the same key.");
        if (problems.Count == 0 && _chkAgent.Checked &&
            !string.IsNullOrWhiteSpace(_txtAgentBind.Text) &&
            !System.Net.IPAddress.TryParse(_txtAgentBind.Text.Trim(), out _))
            problems.Add("Agent bind IP is not a valid address (or leave it empty).");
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