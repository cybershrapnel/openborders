using OpenBorders.Core;

namespace OpenBorders.Ui;

/// <summary>
/// Setup window: configure this machine (name/id/port/key) and the neighbor
/// grid (one machine per side: left/right/up/down), then save + connect.
///
/// Deliberately simpler than the original MWB's drag-the-matrix wizard:
/// fixed side slots instead of free-form dragging. The grid semantics are
/// identical (each side is an edge-handoff direction); see MODDING.md if you
/// want to restore drag-drop matrix editing (the original's frmMatrix.cs is
/// the reference).
/// </summary>
public sealed class SetupForm : Form
{
    private readonly TextBox _txtName = new() { Width = 220 };
    private readonly NumericUpDown _numId = new() { Minimum = 1, Maximum = 254, Width = 70 };
    private readonly NumericUpDown _numPort = new() { Minimum = AppConfig.MinPort, Maximum = AppConfig.MaxPort, Width = 90 };
    private readonly TextBox _txtKey = new() { Width = 320, UseSystemPasswordChar = false };
    private readonly CheckBox _chkClipboard = new() { Text = "Share clipboard with the grid", AutoSize = true };
    private readonly Label _lblStatus = new() { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(560, 0) };

    public SetupForm(AppConfig cfg)
    {
        Text = "OpenBorders — Setup";
        Icon = AppIcon.Get();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        _txtName.Text = cfg.MachineName;
        _numId.Value = Math.Clamp(cfg.MachineId, 1, 254);
        _numPort.Value = Math.Clamp(cfg.Port, AppConfig.MinPort, AppConfig.MaxPort);
        _txtKey.Text = cfg.Key;
        _chkClipboard.Checked = cfg.ShareClipboard;

        TableLayoutPanel root = new()
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 1,
            RowCount = 0,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };

        root.Controls.Add(MakeThisMachinePanel(cfg));
        foreach (NeighborSide side in new[] { NeighborSide.Left, NeighborSide.Right, NeighborSide.Up, NeighborSide.Down })
            root.Controls.Add(MakeNeighborRow(side, cfg));

        FlowLayoutPanel buttons = new() { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
        Button btnSave = new() { Text = "Save && connect", Width = 140, Height = 32 };
        Button btnCancel = new() { Text = "Run in tray", Width = 140, Height = 32 };
        btnSave.Click += (_, _) => TrySave();
        btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        buttons.Controls.Add(btnSave);
        buttons.Controls.Add(btnCancel);
        root.Controls.Add(_lblStatus);
        root.Controls.Add(buttons);

        Controls.Add(root);
        ClientSize = new Size(600, root.GetPreferredSize(Size.Empty).Height + 20);
        AcceptButton = btnSave;
        CancelButton = btnCancel;
    }

    private Control MakeThisMachinePanel(AppConfig cfg)
    {
        GroupBox box = new() { Text = "This machine", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8) };
        TableLayoutPanel t = new() { ColumnCount = 4, RowCount = 3, AutoSize = true, Dock = DockStyle.Top };
        t.Controls.Add(new Label { Text = "Name:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        t.Controls.Add(_txtName, 1, 0);
        t.Controls.Add(new Label { Text = "My machine ID:", AutoSize = true, Anchor = AnchorStyles.Left }, 2, 0);
        t.Controls.Add(_numId, 3, 0);
        t.Controls.Add(new Label { Text = "Port:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        t.Controls.Add(_numPort, 1, 1);
        t.Controls.Add(new Label { Text = "Security key:", AutoSize = true, Anchor = AnchorStyles.Left }, 2, 1);
        t.Controls.Add(_txtKey, 3, 1);
        t.SetColumnSpan(_txtKey, 1);
        FlowLayoutPanel keyRow = new() { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        // (key textbox + generate button side by side in row 1, col 3)
        Button btnGen = new() { Text = "Generate", Width = 90 };
        btnGen.Click += (_, _) => { _txtKey.Text = AppConfig.GenerateKey(); };
        keyRow.Controls.Add(_txtKey);
        keyRow.Controls.Add(btnGen);
        t.Controls.Remove(_txtKey);
        t.Controls.Add(keyRow, 3, 1);
        t.SetColumnSpan(keyRow, 1);

        FlowLayoutPanel clipRow = new() { AutoSize = true };
        clipRow.Controls.Add(_chkClipboard);

        TableLayoutPanel outer = new() { AutoSize = true, ColumnCount = 1, RowCount = 2, Dock = DockStyle.Top };
        outer.Controls.Add(t, 0, 0);
        outer.Controls.Add(clipRow, 0, 1);
        box.Controls.Add(outer);
        return box;
    }

    private Control MakeNeighborRow(NeighborSide side, AppConfig cfg)
    {
        NeighborConfig? existing = cfg.Neighbors.FirstOrDefault(n => n.Side == side);
        GroupBox box = new() { Text = $"Neighbor — {side} side", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8), Tag = side };
        TableLayoutPanel t = new() { ColumnCount = 6, RowCount = 1, AutoSize = true, Dock = DockStyle.Top };
        CheckBox en = new() { Text = "Use", AutoSize = true, Checked = existing?.IsConfigured ?? false };
        TextBox name = new() { Width = 130, Text = existing?.Name ?? "" };
        TextBox host = new() { Width = 150, Text = existing?.Host ?? "" };
        NumericUpDown id = new() { Minimum = 0, Maximum = 254, Width = 60, Value = existing?.MachineId ?? 0 };
        t.Controls.Add(en, 0, 0);
        t.Controls.Add(new Label { Text = "Name:", AutoSize = true }, 1, 0);
        t.Controls.Add(name, 2, 0);
        t.Controls.Add(new Label { Text = "Host (IP or name):", AutoSize = true }, 3, 0);
        t.Controls.Add(host, 4, 0);
        t.Controls.Add(id, 5, 0);
        box.Controls.Add(t);
        box.Tag = (side, en, name, host, id);
        return box;
    }

    private void TrySave()
    {
        // Build the candidate config from the form.
        AppConfig candidate = new()
        {
            MachineId = (uint)_numId.Value,
            MachineName = _txtName.Text.Trim(),
            Port = (int)_numPort.Value,
            Key = _txtKey.Text.Trim(),
            ShareClipboard = _chkClipboard.Checked,
            FirstRun = false,
        };
        foreach (Control c in Controls)
        {
            if (c is not GroupBox g || g.Tag is not ValueTuple<NeighborSide, CheckBox, TextBox, TextBox, NumericUpDown> t)
                continue;
            (NeighborSide side, CheckBox en, TextBox name, TextBox host, NumericUpDown id) = t;
            if (!en.Checked) continue;
            candidate.Neighbors.Add(new NeighborConfig
            {
                Side = side,
                MachineId = (uint)id.Value,
                Name = name.Text.Trim(),
                Host = host.Text.Trim(),
            });
        }

        List<string> problems = candidate.Validate();
        if (problems.Count > 0)
        {
            _lblStatus.Text = string.Join(Environment.NewLine, problems);
            return;
        }

        candidate.Save();
        DialogResult = DialogResult.OK;
        Close();
    }
}