using System.Text.Json;
using OpenBorders.Net;

namespace OpenBorders.Ui;

/// <summary>Remote file browser: lists the CONNECTED peer's share root (its
/// drop folder) and pulls selected files back over the same encrypted
/// sideband (SHA-256 verified, collision-suffixed locally). Non-modal; owned
/// by the viewer window. Dark theme like the rest of the app.</summary>
public sealed class FileBrowserForm : Form
{
    readonly ScreenClient _client;
    readonly string _destDir;
    readonly ListView _list = new();
    readonly Label _status = new() { AutoSize = true, ForeColor = Theme.Dim };
    readonly Button _btnRefresh;
    readonly Button _btnGet;
    bool _busy;

    public FileBrowserForm(ScreenClient client, string destDir)
    {
        _client = client;
        _destDir = destDir;
        Text = "Peer files";
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ClientSize = new Size(560, 400);
        MinimumSize = new Size(420, 260);
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;

        FlowLayoutPanel top = new()
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            Padding = new Padding(12, 10, 12, 6),
            BackColor = Theme.Bar,
        };
        _btnRefresh = Theme.FlatButton("Refresh");
        _btnGet = Theme.FlatButton("Download");
        Button btnClose = Theme.FlatButton("Close");
        _btnRefresh.Click += (_, _) => RefreshList();
        _btnGet.Click += (_, _) => DownloadSelected();
        btnClose.Click += (_, _) => Close();
        top.Controls.Add(_btnRefresh);
        top.Controls.Add(_btnGet);
        top.Controls.Add(btnClose);

        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.BackColor = Theme.Input;
        _list.ForeColor = Theme.Fg;
        _list.BorderStyle = BorderStyle.None;
        _list.Columns.Add("Name", 300);
        _list.Columns.Add("Size", 110);
        _list.Columns.Add("Modified", 130);
        _list.DoubleClick += (_, _) => DownloadSelected();

        Panel bottom = new()
        {
            Dock = DockStyle.Bottom,
            Height = 32,
            BackColor = Theme.Bar,
            Padding = new Padding(12, 7, 12, 0),
        };
        bottom.Controls.Add(_status);

        Controls.Add(_list);
        Controls.Add(bottom);
        Controls.Add(top);

        Shown += (_, _) => RefreshList();
    }

    void RefreshList()
    {
        if (_busy) return;
        _busy = true;
        _btnRefresh.Enabled = false;
        _status.Text = "asking peer…";
        ScreenClient client = _client;
        Task.Run(() =>
        {
            string? json = null;
            string? err = null;
            try { json = client.RequestFileList(); }
            catch (Exception ex) { err = ex.Message; }
            SafeInvoke(() =>
            {
                _busy = false;
                _btnRefresh.Enabled = true;
                _list.Items.Clear();
                if (err != null) { _status.Text = "list failed: " + err; return; }
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(json!);
                    foreach (JsonElement e in doc.RootElement.EnumerateArray())
                    {
                        string n = e.GetProperty("n").GetString() ?? "";
                        long s = e.GetProperty("s").GetInt64();
                        long t = e.GetProperty("t").GetInt64();
                        ListViewItem it = new(n);
                        it.SubItems.Add(FormatSize(s));
                        it.SubItems.Add(new DateTime(t, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                        it.Tag = n;
                        _list.Items.Add(it);
                    }
                    _status.Text = $"{_list.Items.Count} file(s) on the peer — double-click to download";
                }
                catch (Exception ex) { _status.Text = "bad listing: " + ex.Message; }
            });
        });
    }

    void DownloadSelected()
    {
        if (_busy) return;
        if (_list.SelectedItems.Count == 0) { _status.Text = "pick a file first"; return; }
        string name = _list.SelectedItems[0].Tag as string ?? "";
        if (name.Length == 0) return;
        _busy = true;
        _btnGet.Enabled = false;
        _status.Text = $"downloading '{name}'…";
        ScreenClient client = _client;
        string dest = _destDir;
        Task.Run(() =>
        {
            (bool Ok, string Detail) r;
            try { r = client.FetchFile(name, dest); }
            catch (Exception ex) { r = (false, ex.Message); }
            SafeInvoke(() =>
            {
                _busy = false;
                _btnGet.Enabled = true;
                _status.Text = r.Ok
                    ? $"saved: {r.Detail} → {dest}"
                    : "download failed: " + r.Detail;
            });
        });
    }

    static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    void SafeInvoke(Action a)
    {
        try { if (!IsDisposed) Invoke(a); }
        catch { /* form gone */ }
    }
}