using System.Drawing.Drawing2D;
using System.Drawing.Text;
using OpenBorders.Core;
using OpenBorders.Input;
using OpenBorders.Net;
using LinkState = OpenBorders.Net.LinkState; // WinForms also has a LinkState; ours wins here

namespace OpenBorders.Ui;

/// <summary>
/// The matrix editor (grid rebuild) — OpenBorders' answer to MWB's "drag
/// computer thumbnails to match the layout" Machine Setup tab (decompiled
/// frmMatrix.cs), extended past MWB's fixed slots: THIS machine sits in the
/// center of a 5x3 lattice and neighbors are draggable chips, so the grid can
/// form horizontal lines, vertical lines, L-shapes and corners — any
/// arrangement the physical desks allow (x: -2..2, y: -1..1). The center cell
/// shows this machine's real monitor layout (the topology already exchanged
/// over the wire).
///
/// Interaction:
///  - drag a chip to any cell to place it; dropping onto an occupied cell
///    swaps the two machines (MWB matrix behavior);
///  - double-click an empty cell (or right-click it) to open pairing;
///  - double-click a chip to jump focus to that machine;
///  - right-click a chip: jump focus / remove from grid.
///
/// The panel never persists by itself: edits mutate the shared AppConfig and
/// raise NeighborsChanged; the host (MainForm/TrayApp) saves and restarts the
/// mesh. Status colors come from UpdateStates() (host polls once a second).
/// </summary>
public sealed class MatrixPanel : Control
{
    // Lattice bounds — matches PairingManager.FirstFreeCell's reachable set.
    const int MinX = -2, MaxX = 2, MinY = -1, MaxY = 1;
    const int Cols = MaxX - MinX + 1, Rows = MaxY - MinY + 1;
    const int CellGap = 8;

    // Slate palette — same family as the app icon and the hub window.
    static readonly Color Bg = Color.FromArgb(15, 23, 42);
    static readonly Color MonFill = Color.FromArgb(30, 41, 59);
    static readonly Color CenterFill = Color.FromArgb(17, 24, 39);
    static readonly Color MonStroke = Color.FromArgb(51, 65, 85);
    static readonly Color Accent = Color.FromArgb(56, 189, 248);
    static readonly Color Fg = Color.FromArgb(226, 232, 240); // NOT "Text": Control.Text would be hidden
    static readonly Color Dim = Color.FromArgb(100, 116, 139);
    static readonly Color Hint = Color.FromArgb(71, 85, 105);
    static readonly Color Green = Color.FromArgb(34, 197, 94);
    static readonly Color Amber = Color.FromArgb(245, 158, 11);
    static readonly Color Red = Color.FromArgb(239, 68, 68);

    static readonly Font FChip = new("Segoe UI", 9.5f, FontStyle.Bold);
    static readonly Font FSmall = new("Segoe UI", 8f);
    static readonly Font FTiny = new("Segoe UI", 7.5f);
    static readonly Font FChipMid = new("Segoe UI", 8.5f, FontStyle.Bold);
    static readonly Font FChipSml = new("Segoe UI", 7.5f, FontStyle.Bold);
    static readonly Font FPlus = new("Segoe UI", 15f, FontStyle.Bold);

    AppConfig _cfg = new();
    List<MonitorRect> _monitors = new();
    readonly Dictionary<uint, LinkState> _states = new();

    // Layout cache (recomputed on every paint).
    readonly Dictionary<(int X, int Y), RectangleF> _cellRects = new();
    readonly List<RectangleF> _monitorRects = new();
    float _cellSize = 96;

    // Chip hover tooltip (v2.6.1): the full identity that never truncates.
    readonly ToolTip _chipTip = new() { InitialDelay = 300, AutomaticDelay = 200 };
    uint _tipChipId;

    // Drag state.
    NeighborConfig? _drag;
    Point _dragPos;
    (int X, int Y)? _hoverCell;

    /// <summary>Raised after a chip was moved/removed (config object mutated, not saved).</summary>
    public event Action? NeighborsChanged;
    /// <summary>Pairing was requested from an empty cell (arg = that cell's direction).</summary>
    public event Action<NeighborSide>? PairOnSide;
    /// <summary>Jump focus to a machine (chip double-click / context menu).</summary>
    public event Action<uint>? FocusRequested;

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

    void EnsureLayout() { if (_cellRects.Count == 0) LayoutGrid(); }

    void LayoutGrid()
    {
        _cellRects.Clear();
        Rectangle c = ClientRectangle;
        if (c.Width < 320 || c.Height < 220) return;

        const int pad = 16;
        float cell = Math.Min(
            (c.Width - pad * 2 - CellGap * (Cols - 1)) / (float)Cols,
            (c.Height - pad * 2 - CellGap * (Rows - 1)) / (float)Rows);
        cell = Math.Clamp(cell, 60f, 124f);
        _cellSize = cell;

        float gw = cell * Cols + CellGap * (Cols - 1);
        float gh = cell * Rows + CellGap * (Rows - 1);
        float ox = c.Left + (c.Width - gw) / 2f;
        float oy = c.Top + (c.Height - gh) / 2f;
        for (int ix = 0; ix < Cols; ix++)
            for (int iy = 0; iy < Rows; iy++)
                _cellRects[(MinX + ix, MinY + iy)] = new RectangleF(
                    ox + ix * (cell + CellGap), oy + iy * (cell + CellGap), cell, cell);

        LayoutMonitors();
    }

    /// <summary>Scale the real local monitor layout into the center cell.</summary>
    void LayoutMonitors()
    {
        _monitorRects.Clear();
        if (!_cellRects.TryGetValue((0, 0), out RectangleF center)) return;
        RectangleF area = new(center.X + 9, center.Y + 9, center.Width - 18, center.Height - 26);
        if (area.Width < 16 || area.Height < 12) return;

        RectangleF bounds;
        if (_monitors.Count > 0)
        {
            int l = _monitors.Min(m => m.Left), t = _monitors.Min(m => m.Top);
            int r = _monitors.Max(m => m.Right), b = _monitors.Max(m => m.Bottom);
            bounds = new RectangleF(l, t, r - l, b - t);
        }
        else bounds = new RectangleF(0, 0, 1600, 1000);
        if (bounds.Width <= 0 || bounds.Height <= 0) bounds = new RectangleF(0, 0, 1600, 1000);

        float scale = Math.Min(area.Width / bounds.Width, area.Height / bounds.Height);
        float mx = area.Left + (area.Width - bounds.Width * scale) / 2f - bounds.Left * scale;
        float my = area.Top + (area.Height - bounds.Height * scale) / 2f - bounds.Top * scale;
        foreach (MonitorRect m in _monitors)
            _monitorRects.Add(new RectangleF(mx + m.Left * scale, my + m.Top * scale,
                                             m.Width * scale, m.Height * scale));
        if (_monitorRects.Count == 0)
            _monitorRects.Add(new RectangleF(area.Left, area.Top, bounds.Width * scale, bounds.Height * scale));
    }

    /// <summary>Chip rect = its cell, inset. Cells outside the lattice (hand-
    /// edited configs) clamp to the nearest visible cell so they stay grabbable.</summary>
    RectangleF ChipRect(NeighborConfig n)
    {
        int cx = Math.Clamp(n.GridX, MinX, MaxX);
        int cy = Math.Clamp(n.GridY, MinY, MaxY);
        if (!_cellRects.TryGetValue((cx, cy), out RectangleF cell))
            cell = new RectangleF(24, 24, _cellSize, _cellSize);
        const float inset = 5;
        return new RectangleF(cell.X + inset, cell.Y + inset, cell.Width - inset * 2, cell.Height - inset * 2);
    }

    NeighborConfig? ChipAt(Point p)
    {
        foreach (NeighborConfig n in _cfg.Neighbors.Where(n => n.IsConfigured))
            if (ChipRect(n).Contains(p)) return n;
        return null;
    }

    bool TryCellAt(Point p, out int cx, out int cy)
    {
        foreach (KeyValuePair<(int, int), RectangleF> kv in _cellRects)
            if (kv.Value.Contains(p)) { cx = kv.Key.Item1; cy = kv.Key.Item2; return true; }
        cx = cy = 0;
        return false;
    }

    NeighborConfig? NeighborAt(int x, int y, NeighborConfig? exclude) =>
        _cfg.Neighbors.FirstOrDefault(n => n.IsConfigured && n != exclude && n.GridX == x && n.GridY == y);

    static NeighborSide SideForCell(int x, int y) => (x, y) switch
    {
        (_, 0) when x != 0 => x > 0 ? NeighborSide.Right : NeighborSide.Left,
        (0, _) when y != 0 => y > 0 ? NeighborSide.Down : NeighborSide.Up,
        _ => Math.Abs(x) >= Math.Abs(y)
            ? (x > 0 ? NeighborSide.Right : NeighborSide.Left)
            : (y > 0 ? NeighborSide.Down : NeighborSide.Up),
    };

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
        LayoutGrid();
        g.Clear(Bg);
        if (_cellRects.Count == 0) return;

        // Cells (center drawn separately below).
        foreach (KeyValuePair<(int, int), RectangleF> kv in _cellRects)
        {
            (int x, int y) = kv.Key;
            if (x == 0 && y == 0) continue;
            bool hovered = _drag != null && _hoverCell == kv.Key;
            bool empty = NeighborAt(x, y, _drag) == null;
            using GraphicsPath path = Rounded(kv.Value, 10);
            if (hovered)
            {
                using SolidBrush hb = new(Color.FromArgb(26, 56, 189, 248));
                g.FillPath(hb, path);
            }
            using Pen pen = new(hovered ? Accent : MonStroke, hovered ? 2f : 1.1f) { DashStyle = DashStyle.Dot };
            g.DrawPath(pen, path);
            if (empty && !hovered)
                TextRenderer.DrawText(g, "+", FPlus,
                    new Rectangle((int)kv.Value.X, (int)kv.Value.Y, (int)kv.Value.Width, (int)kv.Value.Height),
                    Hint, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        // v2.6.7: THIS machine's cell — its canonical cell from the swarm roster
        // (master = (0,0) = lattice center on every screen; nobody re-centers).
        // Off-lattice fallback keeps the legacy center rendering.
        (int, int) selfKey = (_cfg.SelfGridX, _cfg.SelfGridY);
        if (!_cellRects.ContainsKey(selfKey)) selfKey = (0, 0);
        if (_cellRects.TryGetValue(selfKey, out RectangleF center))
        {
            using GraphicsPath cpath = Rounded(center, 10);
            using (SolidBrush cf = new(CenterFill)) g.FillPath(cf, cpath);
            using Pen cpen = new(Accent, 2f);
            g.DrawPath(cpen, cpath);

            int primaryIdx = _monitors.FindIndex(m => m.IsPrimary);
            if (primaryIdx < 0) primaryIdx = 0;
            for (int i = 0; i < _monitorRects.Count; i++)
            {
                RectangleF r = _monitorRects[i];
                bool primary = i == primaryIdx;
                using GraphicsPath mpath = Rounded(r, 4);
                using (SolidBrush mf = new(MonFill)) g.FillPath(mf, mpath);
                using Pen mpen = new(primary ? Accent : MonStroke, primary ? 1.8f : 1f);
                g.DrawPath(mpen, mpath);
            }

            string name = string.IsNullOrWhiteSpace(_cfg.MachineName) ? "This PC" : _cfg.MachineName;
            TextRenderer.DrawText(g, name, FSmall,
                new Rectangle((int)center.X + 2, (int)(center.Bottom - 18), (int)center.Width - 4, 14),
                Fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis
                     | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        // Chips (the dragged one last, on top, with a shadow).
        foreach (NeighborConfig n in _cfg.Neighbors.Where(n => n.IsConfigured && n != _drag))
            DrawChip(g, n, ChipRect(n), false);
        if (_drag != null)
        {
            float s = _cellSize - 10;
            DrawChip(g, _drag, new RectangleF(_dragPos.X - s / 2f, _dragPos.Y - s / 2f, s, s), true);
        }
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

        // Content vertically centered so the card works at any cell size.
        float top = rect.Y + Math.Max(8, (rect.Height - 52) / 2f);
        // Status LED top-right so the name line gets the full chip width.
        using (SolidBrush dot = new(st))
            g.FillEllipse(dot, rect.Right - 15, top + 2, 8, 8);

        string name = string.IsNullOrWhiteSpace(n.Name) ? $"machine {n.MachineId}" : n.Name;
        Rectangle nameRect = new((int)rect.X + 10, (int)top - 1, (int)rect.Width - 30, 18);
        // Adaptive name font: shrink until it fits (long hostnames stay legible
        // instead of ellipsizing at 9.5pt); the tooltip carries the full text.
        Font nameFont = FChip;
        if (TextRenderer.MeasureText(g, name, FChip).Width > nameRect.Width) nameFont = FChipMid;
        if (TextRenderer.MeasureText(g, name, nameFont).Width > nameRect.Width) nameFont = FChipSml;
        TextRenderer.DrawText(g, name, nameFont, nameRect,
            Fg, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        // Full endpoint on its own line (v2.6.1): "id N · host" used to eat the
        // width and truncate the IP to "192.1..."; the id moved to the tiny line.
        string sub = n.Host.Trim().Length > 0 ? n.Host.Trim() : $"id {n.MachineId}";
        TextRenderer.DrawText(g, sub, FSmall,
            new Rectangle((int)rect.X + 10, (int)top + 21, (int)rect.Width - 18, 15),
            Dim, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        // Tiny id + cell coordinate (roomy cards only) — sanity-check lines/L-shapes.
        if (rect.Height >= 80)
            TextRenderer.DrawText(g, $"id {n.MachineId} · {n.GridX},{n.GridY}", FTiny,
                new Rectangle((int)rect.Right - 88, (int)rect.Bottom - 15, 80, 13),
                Hint, TextFormatFlags.Right | TextFormatFlags.NoPrefix);
    }

    // ---- interaction ----

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        EnsureLayout();
        if (e.Button == MouseButtons.Right)
        {
            NeighborConfig? n = ChipAt(e.Location);
            if (n != null) { ShowChipMenu(n, e.Location); return; }
            if (TryCellAt(e.Location, out int cx, out int cy)
                && (cx != 0 || cy != 0) && NeighborAt(cx, cy, null) == null)
            {
                ContextMenuStrip menu = new();
                ToolStripMenuItem pair = new("Pair a machine here…");
                int px = cx, py = cy;
                pair.Click += (_, _) => PairOnSide?.Invoke(SideForCell(px, py));
                menu.Items.Add(pair);
                menu.Show(this, e.Location);
            }
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            NeighborConfig? n = ChipAt(e.Location);
            if (n != null)
            {
                _chipTip.RemoveAll();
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
            if (TryCellAt(e.Location, out int hx, out int hy)
                && (hx != 0 || hy != 0)
                && !(hx == _drag.GridX && hy == _drag.GridY))
                _hoverCell = (hx, hy);
            else
                _hoverCell = null;
            Cursor = Cursors.SizeAll;
            Invalidate();
        }
        else
        {
            NeighborConfig? hover = ChipAt(e.Location);
            Cursor = hover != null ? Cursors.Hand : Cursors.Default;
            uint hoverId = hover?.MachineId ?? 0;
            if (hoverId != _tipChipId)
            {
                _tipChipId = hoverId;
                _chipTip.RemoveAll();
                if (hover != null)
                {
                    string state = _states.TryGetValue(hover.MachineId, out LinkState ls) ? ls.ToString() : "unknown";
                    string hoverName = string.IsNullOrWhiteSpace(hover.Name) ? $"machine {hover.MachineId}" : hover.Name;
                    _chipTip.Show(
                        $"{hoverName}\n"
                        + $"id {hover.MachineId} · {hover.Host}:{hover.Port}\n"
                        + $"status: {state} · cell ({hover.GridX},{hover.GridY})",
                        this, e.X, e.Y + 20, 4000);
                }
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_drag == null) return;
        NeighborConfig n = _drag;
        _drag = null;
        _hoverCell = null;
        Capture = false;
        EnsureLayout();
        if (TryCellAt(e.Location, out int dx, out int dy)
            && (dx != 0 || dy != 0)                    // never onto ourselves
            && (dx != n.GridX || dy != n.GridY))       // dropped back home: no-op
        {
            NeighborConfig? occupant = NeighborAt(dx, dy, n);
            if (occupant != null)
            {
                occupant.GridX = n.GridX; // swap cells, like MWB's matrix
                occupant.GridY = n.GridY;
            }
            n.GridX = dx;
            n.GridY = dy;
            NeighborsChanged?.Invoke();
        }
        Invalidate();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        EnsureLayout();
        NeighborConfig? n = ChipAt(e.Location);
        if (n != null)
        {
            FocusRequested?.Invoke(n.MachineId); // jump focus to that machine
            return;
        }
        if (TryCellAt(e.Location, out int cx, out int cy)
            && (cx != 0 || cy != 0) && NeighborAt(cx, cy, null) == null)
            PairOnSide?.Invoke(SideForCell(cx, cy));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _chipTip.RemoveAll();
        _tipChipId = 0;
        if (_drag == null) Cursor = Cursors.Default;
    }

    void ShowChipMenu(NeighborConfig n, Point at)
    {
        ContextMenuStrip menu = new();
        ToolStripMenuItem focus = new("Jump focus to this machine");
        focus.Click += (_, _) => FocusRequested?.Invoke(n.MachineId);
        ToolStripMenuItem remove = new("Remove from grid");
        remove.Click += (_, _) =>
        {
            _cfg.Neighbors.Remove(n);
            NeighborsChanged?.Invoke();
            Invalidate();
        };
        menu.Items.Add(focus);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(remove);
        menu.Show(this, at);
    }
}