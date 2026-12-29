using System.Drawing.Drawing2D;
using System.Drawing.Text;
using OpenBorders.Core;
using OpenBorders.Input;
using OpenBorders.Net;
using LinkState = OpenBorders.Net.LinkState; // WinForms also has a LinkState; ours wins here

namespace OpenBorders.Ui;

/// <summary>
/// The matrix editor — OpenBorders' answer to MWB's "drag computer thumbnails
/// to match the layout" Machine Setup tab (decompiled frmMatrix.cs),
/// modernized: instead of MWB's abstract 2-row slots we draw THIS machine's
/// real monitor layout (the topology we already exchange over the wire) in
/// the middle, with one drop zone per edge.
///
/// Interaction:
///  - drag a machine chip between zones to reassign its side; if the target
///    zone is occupied the two machines swap sides (MWB matrix behavior);
///  - double-click an empty zone to open the pairing window;
///  - right-click a chip: Edit details / Remove from grid.
///
/// The panel never persists by itself: edits mutate the shared AppConfig and
/// raise NeighborsChanged; the host (MainForm/TrayApp) saves and restarts the
/// mesh. Status colors come from UpdateStates() (host polls once a second).
/// </summary>
public sealed class MatrixPanel : Control
{
    // Slate palette — same family as the app icon.
    static readonly Color Bg = Color.FromArgb(15, 23, 42);
    static readonly Color MonFill = Color.FromArgb(30, 41, 59);
    static readonly Color MonStroke = Color.FromArgb(51, 65, 85);
    static readonly Color Accent = Color.FromArgb(56, 189, 248);
    static readonly Color Fg = Color.FromArgb(226, 232, 240); // NOT "Text": Control.Text would be hidden
    static readonly Color Dim = Color.FromArgb(100, 116, 139);
    static readonly Color Hint = Color.FromArgb(71, 85, 105);
    static readonly Color Green = Color.FromArgb(34, 197, 94);
    static readonly Color Amber = Color.FromArgb(245, 158, 11);
    static readonly Color Red = Color.FromArgb(239, 68, 68);

    const int ChipW = 112, ChipH = 52;

    static readonly Font FTitle = new("Segoe UI", 12f, FontStyle.Bold);
    static readonly Font FChip = new("Segoe UI", 9.5f, FontStyle.Bold);
    static readonly Font FSmall = new("Segoe UI", 8f);
    static readonly Font FTiny = new("Segoe UI", 7.5f);

    AppConfig _cfg = new();
    List<MonitorRect> _monitors = new();
    readonly Dictionary<uint, LinkState> _states = new();

    // Layout cache (recomputed on paint/resize).
    readonly List<RectangleF> _monitorRects = new();
    readonly Dictionary<NeighborSide, RectangleF> _zones = new();

    // Drag state.
    NeighborConfig? _drag;
    Point _dragPos;
    NeighborSide? _hover;

    /// <summary>Raised after a chip was moved/removed (config object mutated, not saved).</summary>
    public event Action? NeighborsChanged;
    /// <summary>Double-click on an empty zone: open pairing for that edge.</summary>
    public event Action<NeighborSide>? PairOnSide;
    /// <summary>Context-menu "Edit details…".</summary>
    public event Action<NeighborConfig>? EditDetails;

    public MatrixPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Bg;
        TabStop = false;
    }

    public void SetConfig(AppConfig cfg) { _cfg = cfg; Invalidate(); }
    public void SetMonitors(List<MonitorRect> monitors) { _monitors = monitors; Invalidate(); }

    public void UpdateStates(IReadOnlyList<NeighborStatus> statuses)
    {
        _states.Clear();
        foreach (NeighborStatus s in statuses)
            _states[s.Config.MachineId] = s.State;
        if (Visible) Invalidate();
    }

    // ---- layout ----

    void EnsureLayout()
    {
        if (_zones.Count == 0) Layout();
    }

    void Layout()
    {
        _monitorRects.Clear();
        _zones.Clear();
        Rectangle c = ClientRectangle;
        if (c.Width < 240 || c.Height < 180) return;

        const int gap = 10;
        int zl = ChipW + 20;   // left/right zone band width
        int zt = ChipH + 22;   // top/bottom zone band height
        RectangleF center = new(c.Left + zl + gap, c.Top + zt + gap,
                                c.Width - 2 * (zl + gap), c.Height - 2 * (zt + gap));
        if (center.Width < 80 || center.Height < 60) return;

        // Monitor cluster bounds (single virtual 16:10 screen if enumeration failed).
        RectangleF bounds;
        if (_monitors.Count > 0)
        {
            int l = _monitors.Min(m => m.Left), t = _monitors.Min(m => m.Top);
            int r = _monitors.Max(m => m.Right), b = _monitors.Max(m => m.Bottom);
            bounds = new RectangleF(l, t, r - l, b - t);
        }
        else bounds = new RectangleF(0, 0, 1600, 1000);
        if (bounds.Width <= 0 || bounds.Height <= 0) bounds = new RectangleF(0, 0, 1600, 1000);

        float scale = Math.Min(center.Width / bounds.Width, center.Height / bounds.Height);
        float ox = center.Left + (center.Width - bounds.Width * scale) / 2 - bounds.Left * scale;
        float oy = center.Top + (center.Height - bounds.Height * scale) / 2 - bounds.Top * scale;
        foreach (MonitorRect m in _monitors)
            _monitorRects.Add(new RectangleF(ox + m.Left * scale, oy + m.Top * scale,
                                             m.Width * scale, m.Height * scale));
        if (_monitorRects.Count == 0)
            _monitorRects.Add(new RectangleF(ox, oy, bounds.Width * scale, bounds.Height * scale));

        RectangleF cluster = _monitorRects[0];
        foreach (RectangleF r in _monitorRects) cluster = RectangleF.Union(cluster, r);

        // Zones hug each edge of the monitor cluster.
        _zones[NeighborSide.Left] = new RectangleF(c.Left + 2, cluster.Top, ChipW + 12, cluster.Height);
        _zones[NeighborSide.Right] = new RectangleF(c.Right - ChipW - 14, cluster.Top, ChipW + 12, cluster.Height);
        _zones[NeighborSide.Up] = new RectangleF(cluster.Left, c.Top + 2, cluster.Width, ChipH + 12);
        _zones[NeighborSide.Down] = new RectangleF(cluster.Left, c.Bottom - ChipH - 14, cluster.Width, ChipH + 12);
    }

    RectangleF ChipRect(NeighborConfig n)
    {
        if (!_zones.TryGetValue(n.Side, out RectangleF z))
            z = new RectangleF(20, 20, ChipW, ChipH);
        return new RectangleF(z.X + (z.Width - ChipW) / 2f, z.Y + (z.Height - ChipH) / 2f, ChipW, ChipH);
    }

    NeighborConfig? ChipAt(Point p)
    {
        foreach (NeighborConfig n in _cfg.Neighbors.Where(n => n.IsConfigured))
            if (ChipRect(n).Contains(p)) return n;
        return null;
    }

    NeighborSide? ZoneAt(Point p)
    {
        foreach ((NeighborSide side, RectangleF z) in _zones)
            if (z.Contains(p)) return side;
        return null;
    }

    bool OccupiedByOther(NeighborSide side) =>
        _cfg.Neighbors.Any(n => n.IsConfigured && n.Side == side && n != _drag);

    Color StatusColor(uint id)
    {
        if (!_states.TryGetValue(id, out LinkState s)) return Dim;
        return s switch
        {
            LinkState.Connected => Green,
            LinkState.Connecting => Amber,
            LinkState.Failed => Red,
            _ => Dim,
        };
    }

    static GraphicsPath Rounded(RectangleF r, float radius)
    {
        GraphicsPath p = new();
        float d = Math.Min(Math.Min(radius * 2, r.Width), r.Height);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ---- painting ----

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        Layout();
        g.Clear(Bg);
        if (_zones.Count == 0) return;

        // Drop zones (under monitors and chips).
        foreach ((NeighborSide side, RectangleF z) in _zones)
        {
            bool hovered = _drag != null && _hover == side;
            bool occupied = OccupiedByOther(side);
            using GraphicsPath zp = Rounded(z, 10);
            if (hovered)
            {
                using SolidBrush hb = new(Color.FromArgb(26, 56, 189, 248));
                g.FillPath(hb, zp);
            }
            using Pen pen = new(hovered ? Accent : MonStroke, hovered ? 2f : 1.2f) { DashStyle = DashStyle.Dot };
            g.DrawPath(pen, zp);

            using (Font fl = FTiny)
                TextRenderer.DrawText(g, side.ToString().ToUpperInvariant(), fl,
                    new Rectangle((int)z.X + 8, (int)z.Y + 4, (int)z.Width - 12, 14),
                    hovered ? Accent : Dim, TextFormatFlags.Left | TextFormatFlags.NoPrefix);

            if (!occupied && !hovered)
                TextRenderer.DrawText(g, "drop PC here\n(double-click = pair)", FSmall,
                    new Rectangle((int)z.X, (int)z.Y + 16, (int)z.Width, (int)z.Height - 20),
                    Hint,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        // Monitors — the real local layout.
        int primaryIdx = _monitors.FindIndex(m => m.IsPrimary);
        if (primaryIdx < 0) primaryIdx = 0;
        for (int i = 0; i < _monitorRects.Count; i++)
        {
            RectangleF r = _monitorRects[i];
            bool primary = i == primaryIdx;
            using GraphicsPath path = Rounded(r, 12);
            using (SolidBrush fill = new(MonFill)) g.FillPath(fill, path);
            using Pen pen = new(primary ? Accent : MonStroke, primary ? 2.5f : 1.5f);
            g.DrawPath(pen, path);
            if (!primary && _monitors.Count > 1)
                TextRenderer.DrawText(g, $"DISPLAY {i + 1}", FTiny,
                    new Rectangle((int)r.X + 10, (int)r.Y + 7, (int)r.Width - 16, 14),
                    Dim, TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }

        // "This machine" label centered on the primary monitor.
        if (_monitorRects.Count > primaryIdx)
        {
            RectangleF r = _monitorRects[primaryIdx];
            float cy = r.Y + r.Height / 2f;
            string name = string.IsNullOrWhiteSpace(_cfg.MachineName) ? "This PC" : _cfg.MachineName;
            TextRenderer.DrawText(g, name, FTitle,
                new Rectangle((int)r.X, (int)cy - 24, (int)r.Width, 24), Fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, $"this machine · id {_cfg.MachineId}", FSmall,
                new Rectangle((int)r.X, (int)cy + 2, (int)r.Width, 16), Dim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        }

        // Chips (the dragged one last, on top, with a shadow).
        foreach (NeighborConfig n in _cfg.Neighbors.Where(n => n.IsConfigured && n != _drag))
            DrawChip(g, n, ChipRect(n), false);
        if (_drag != null)
            DrawChip(g, _drag, new RectangleF(_dragPos.X - ChipW / 2f, _dragPos.Y - ChipH / 2f, ChipW, ChipH), true);
    }

    void DrawChip(Graphics g, NeighborConfig n, RectangleF rect, bool dragging)
    {
        Color st = StatusColor(n.MachineId);
        if (dragging)
        {
            using GraphicsPath shp = Rounded(new RectangleF(rect.X + 3, rect.Y + 4, rect.Width, rect.Height), 9);
            using SolidBrush sb = new(Color.FromArgb(96, 0, 0, 0));
            g.FillPath(sb, shp);
        }
        using GraphicsPath path = Rounded(rect, 9);
        using (SolidBrush bg = new(dragging ? Color.FromArgb(51, 65, 85) : MonFill)) g.FillPath(bg, path);
        using Pen pen = new(st, 1.6f);
        g.DrawPath(pen, path);

        using (SolidBrush dot = new(st))
            g.FillEllipse(dot, rect.X + 9, rect.Y + 9, 9, 9);

        string name = string.IsNullOrWhiteSpace(n.Name) ? $"machine {n.MachineId}" : n.Name;
        TextRenderer.DrawText(g, name, FChip,
            new Rectangle((int)rect.X + 23, (int)rect.Y + 4, (int)rect.Width - 30, 18),
            Fg, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        string sub = $"id {n.MachineId}" + (n.Host.Trim().Length > 0 ? $" · {n.Host}" : "");
        TextRenderer.DrawText(g, sub, FSmall,
            new Rectangle((int)rect.X + 9, (int)rect.Y + 26, (int)rect.Width - 16, 16),
            Dim, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
    }

    // ---- interaction ----

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        EnsureLayout();
        if (e.Button == MouseButtons.Right)
        {
            NeighborConfig? n = ChipAt(e.Location);
            if (n != null) ShowChipMenu(n, e.Location);
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            NeighborConfig? n = ChipAt(e.Location);
            if (n != null)
            {
                _drag = n;
                _dragPos = e.Location;
                Capture = true;
                Invalidate();
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag != null)
        {
            _dragPos = e.Location;
            NeighborSide? z = ZoneAt(e.Location);
            _hover = z != null && z != _drag.Side ? z : null;
            Cursor = Cursors.SizeAll;
            Invalidate();
        }
        else
        {
            Cursor = ChipAt(e.Location) != null ? Cursors.Hand : Cursors.Default;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_drag == null) return;
        NeighborConfig n = _drag;
        _drag = null;
        _hover = null;
        Capture = false;
        EnsureLayout();
        // Pattern-match to a non-nullable local: the lambda below captures it,
        // and nullable flow analysis does not survive lambda capture here.
        if (ZoneAt(e.Location) is NeighborSide dropSide && dropSide != n.Side)
        {
            NeighborConfig? occupant = _cfg.Neighbors
                .FirstOrDefault(o => o != n && o.IsConfigured && o.Side == dropSide);
            if (occupant != null) occupant.Side = n.Side; // swap, like MWB's matrix
            n.Side = dropSide;
            NeighborsChanged?.Invoke();
        }
        Invalidate();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        EnsureLayout();
        if (ZoneAt(e.Location) is NeighborSide s && !OccupiedByOther(s))
            PairOnSide?.Invoke(s);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_drag == null) Cursor = Cursors.Default;
    }

    void ShowChipMenu(NeighborConfig n, Point at)
    {
        ContextMenuStrip menu = new();
        ToolStripMenuItem edit = new("Edit details…");
        edit.Click += (_, _) => EditDetails?.Invoke(n);
        ToolStripMenuItem remove = new("Remove from grid");
        remove.Click += (_, _) =>
        {
            _cfg.Neighbors.Remove(n);
            NeighborsChanged?.Invoke();
            Invalidate();
        };
        menu.Items.Add(edit);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(remove);
        menu.Show(this, at);
    }
}