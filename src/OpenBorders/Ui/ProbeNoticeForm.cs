using System;
using System.Drawing;
using System.Windows.Forms;

namespace OpenBorders.Ui;

/// <summary>"Someone is scanning for the swarm" notice (v2.6) — shown by
/// TrayApp when the resident ProbeWatcher hears a pairing probe from an IP
/// the operator hasn't suppressed. Buttons: open a pairing window for them /
/// not now / never ask about this IP again (persisted per-IP).</summary>
public sealed class ProbeNoticeForm : Form
{
    public string ScanIp { get; }
    public bool OpenPairing { get; private set; }
    public bool NeverAskThisIp { get; private set; }

    public ProbeNoticeForm(string ip, string machineName)
    {
        ScanIp = ip;
        Text = "Swarm scan detected";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(480, 200);
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;
        Font = new Font("Segoe UI", 9f);

        string who = string.IsNullOrEmpty(machineName) ? "A machine" : machineName;
        Label lbl = new()
        {
            Text = who + " (" + ip + ") is scanning the network for the swarm.\n\n"
                 + "Open a pairing window so it can join? (Pairing stays\n"
                 + "time-boxed and key-wrapped exactly as usual.)",
            AutoSize = false,
            Bounds = new Rectangle(20, 16, 440, 92),
            ForeColor = Theme.Fg,
        };
        Controls.Add(lbl);

        Button open = new() { Text = "Open pairing window", Bounds = new Rectangle(20, 120, 175, 36) };
        open.FlatStyle = FlatStyle.Flat;
        open.Click += (_, _) => { OpenPairing = true; Close(); };
        Button later = new() { Text = "Not now", Bounds = new Rectangle(205, 120, 95, 36) };
        later.FlatStyle = FlatStyle.Flat;
        later.Click += (_, _) => Close();
        Button never = new() { Text = "Don't ask again\nfor this IP", Bounds = new Rectangle(310, 112, 150, 52) };
        never.FlatStyle = FlatStyle.Flat;
        never.Click += (_, _) => { NeverAskThisIp = true; Close(); };
        Controls.Add(open);
        Controls.Add(later);
        Controls.Add(never);
        AcceptButton = open;
        CancelButton = later;
    }
}