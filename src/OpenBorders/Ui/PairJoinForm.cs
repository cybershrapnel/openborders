using System.Net.Sockets;
using OpenBorders.Core;

namespace OpenBorders.Ui;

/// <summary>
/// JOINER side of LAN pairing: scan for open pairing windows on the network,
/// pick one, and join — the key, machine id and neighbor entry are delivered
/// encrypted (ECDH + AES-GCM) and applied automatically. No typing anywhere.
/// </summary>
public sealed class PairJoinForm : Form
{
    private readonly AppConfig _cfg;
    private readonly ListBox _lstOffers = new();
    private readonly Button _btnScan = new() { Text = "Scan for PCs" };
    private readonly Button _btnJoin = new() { Text = "Join selected", Enabled = false };
    private readonly Label _lblState = new() { AutoSize = true };
    private readonly Label _lblHint = new()
    {
        Text = "The other machine must have its pairing window OPEN right now\n" +
               "(its tray icon → “Pair new PC…”). Scanning takes a few seconds.",
        AutoSize = true, ForeColor = SystemColors.GrayText,
    };
    private List<PairOffer> _offers = new();

    public PairJoinForm(AppConfig cfg)
    {
        _cfg = cfg;

        Text = "Join a PC on this network";
        Icon = AppIcon.Get();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(430, 300);
        StartPosition = FormStartPosition.CenterParent;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 1,
            RowCount = 6,
        };
        layout.Controls.Add(_lblState, 0, 0);
        layout.Controls.Add(_btnScan, 0, 1);

        var offersLabel = new Label { Text = "Pairing windows found:", AutoSize = true };
        layout.Controls.Add(offersLabel, 0, 2);
        _lstOffers.Height = 110;
        _lstOffers.SelectedIndexChanged += (_, _) => _btnJoin.Enabled = _lstOffers.SelectedIndex >= 0;
        _lstOffers.DoubleClick += (_, _) => { if (_lstOffers.SelectedIndex >= 0) DoJoin(); };
        layout.Controls.Add(_lstOffers, 0, 3);
        layout.Controls.Add(_lblHint, 0, 4);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Padding = new Padding(8) };
        buttons.Controls.Add(new Button { Text = "Close", DialogResult = DialogResult.Cancel });
        buttons.Controls.Add(_btnJoin);
        layout.Controls.Add(buttons, 0, 5);

        Controls.Add(layout);
        CancelButton = buttons.Controls[0] as Button;
        AcceptButton = _btnJoin;

        _btnScan.Click += (_, _) => DoScan();
        _btnJoin.Click += (_, _) => DoJoin();

        UpdateState("Press “Scan for PCs”.");
    }

    private void UpdateState(string text) => _lblState.Text = text;

    private void DoScan()
    {
        _btnScan.Enabled = false;
        _btnJoin.Enabled = false;
        _lstOffers.Items.Clear();
        UpdateState("Scanning the network for pairing windows…");

        Task.Run(() =>
        {
            List<PairOffer> offers;
            try { offers = PairingManager.ScanForOffers(4000, _cfg.MachineName); }
            catch (Exception ex) { offers = new List<PairOffer>(); UpdateStateSafe($"scan failed: {ex.Message}"); return; }
            BeginInvoke(() =>
            {
                _offers = offers;
                _lstOffers.Items.Clear();
                foreach (PairOffer o in offers) _lstOffers.Items.Add(o.ToString());
                _btnScan.Enabled = true;
                UpdateState(offers.Count == 0
                    ? "No pairing windows found. Is OpenBorders running on the other PC with its window open?"
                    : $"{offers.Count} window(s) found — pick one and press “Join selected”.");
            });
        });
    }

    private void DoJoin()
    {
        if (_lstOffers.SelectedIndex < 0 || _lstOffers.SelectedIndex >= _offers.Count) return;
        PairOffer offer = _offers[_lstOffers.SelectedIndex];

        _btnScan.Enabled = false;
        _btnJoin.Enabled = false;
        UpdateState($"Joining {offer.Name}…");

        Task.Run(() =>
        {
            (bool ok, string message, JoinGrant? grant) result;
            try
            {
                result = PairingManager.JoinAt(offer.Endpoint, offer, _cfg,
                    Environment.MachineName, _cfg.Port);
            }
            catch (Exception ex) { result = (false, $"unexpected: {ex.Message}", null); }

            BeginInvoke(() =>
            {
                if (result.ok)
                {
                    try { _cfg.Save(); } catch { }
                    UpdateState($"✓ {result.message}. Reloading…");
                    MessageBox.Show(this,
                        $"Joined {offer.Name}!\n\n{result.message}\n\n" +
                        "This machine will now connect automatically.\n" +
                        "(You can drag this machine to any cell of the matrix later.)",
                        "Join a PC", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    DialogResult = DialogResult.OK;
                    Close();
                }
                else
                {
                    UpdateState($"✗ {result.message}");
                    MessageBox.Show(this, result.message, "Join failed",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _btnScan.Enabled = true;
                    _btnJoin.Enabled = _lstOffers.SelectedIndex >= 0;
                }
            });
        });
    }

    private void UpdateStateSafe(string text)
    {
        try { BeginInvoke(() => UpdateState(text)); } catch { UpdateState(text); }
    }
}