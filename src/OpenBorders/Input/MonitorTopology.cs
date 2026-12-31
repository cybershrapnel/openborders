using System.Buffers.Binary;
using OpenBorders.Core;

namespace OpenBorders.Input;

/// <summary>
/// One monitor rectangle in virtual-desktop physical pixels (origins can be
/// negative on multi-monitor setups). Same coordinate space as
/// <see cref="Native.GetVirtualDesktopBounds"/> and SendInput absolute
/// mapping, so the three never disagree.
/// </summary>
public readonly record struct MonitorRect(int Left, int Top, int Width, int Height, bool IsPrimary)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    /// <summary>Horizontal overlap width with another monitor (0 when they
    /// are side by side). Used to pick the landing monitor for up/down
    /// handoffs in stacked layouts.</summary>
    public int OverlapX(MonitorRect o) => Math.Min(Right, o.Right) - Math.Max(Left, o.Left);
}

/// <summary>
/// Multi-monitor awareness for protocol v2 (the "one big screen" fix).
///
/// The original problem: focus handoff normalized the cursor position over
/// the WHOLE virtual desktop and the receiver mapped that ratio back over
/// ITS whole virtual desktop. On multi-monitor grids with different layouts
/// the cursor lands on the wrong monitor — and the next click hits whatever
/// button happens to be there.
///
/// The fix: every machine publishes its monitor layout (Topology packet,
/// EnumDisplayMonitors order). The giver of focus picks the landing monitor
/// from the RECEIVER's own published list (so the index is valid on the
/// receiver), normalizes the across-axis position within the monitor the
/// cursor is leaving, and the receiver lands inside the targeted monitor.
/// </summary>
public static class MonitorTopology
{
    /// <summary>Wire size per monitor: x,y,w,h (i32 LE) + isPrimary (u32 LE).</summary>
    public const int WireBytesPerMonitor = 20;
    public const int MaxMonitors = 32; // sanity cap on decode

    /// <summary>
    /// Enumerate this machine's monitors in EnumDisplayMonitors order — the
    /// order that goes on the wire, because peers index into exactly this
    /// list. Falls back to a single virtual-desktop monitor if enumeration
    /// unexpectedly returns nothing (keeps the app functional).
    /// </summary>
    public static List<MonitorRect> GetLocalMonitors()
    {
        List<MonitorRect> result = new();
        const uint MonitorInfofPrimary = 1;
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr hMon, IntPtr hdc, ref Native.RECT rc, IntPtr data) =>
            {
                Native.MONITORINFO mi = new() { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
                if (Native.GetMonitorInfo(hMon, ref mi))
                {
                    result.Add(new MonitorRect(
                        mi.rcMonitor.left, mi.rcMonitor.top,
                        mi.rcMonitor.right - mi.rcMonitor.left,
                        mi.rcMonitor.bottom - mi.rcMonitor.top,
                        (mi.dwFlags & MonitorInfofPrimary) != 0));
                }
                return true;
            }, IntPtr.Zero);

        if (result.Count == 0)
        {
            Native.RECT d = Native.GetVirtualDesktopBounds();
            result.Add(new MonitorRect(d.left, d.top, d.right - d.left, d.bottom - d.top, true));
        }
        return result;
    }

    /// <summary>u32 count + 20 bytes per monitor (see WireBytesPerMonitor).</summary>
    public static byte[] Encode(List<MonitorRect> monitors)
    {
        int count = Math.Min(monitors.Count, MaxMonitors);
        byte[] b = new byte[4 + count * WireBytesPerMonitor];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)count);
        for (int i = 0; i < count; i++)
        {
            MonitorRect m = monitors[i];
            int o = 4 + i * WireBytesPerMonitor;
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o), m.Left);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o + 4), m.Top);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o + 8), m.Width);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o + 12), m.Height);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 16), m.IsPrimary ? 1u : 0u);
        }
        return b;
    }

    /// <summary>Decode a Topology blob; returns an empty list on anything
    /// malformed (the peer then falls back to legacy mapping).</summary>
    public static List<MonitorRect> Decode(byte[] blob)
    {
        List<MonitorRect> result = new();
        if (blob.Length < 4) return result;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(blob);
        if (count == 0 || count > MaxMonitors) return result;
        if (blob.Length < 4 + (int)count * WireBytesPerMonitor) return result;
        for (uint i = 0; i < count; i++)
        {
            int o = 4 + (int)i * WireBytesPerMonitor;
            int left = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(o));
            int top = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(o + 4));
            int width = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(o + 8));
            int height = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(o + 12));
            bool primary = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(o + 16)) != 0;
            if (width <= 0 || height <= 0) return new List<MonitorRect>(); // garbage; reject whole layout
            result.Add(new MonitorRect(left, top, width, height, primary));
        }
        return result;
    }

    /// <summary>The monitor containing a point, or null.</summary>
    public static MonitorRect? At(List<MonitorRect> monitors, int x, int y)
    {
        foreach (MonitorRect m in monitors)
            if (m.Contains(x, y)) return m;
        return null;
    }

    /// <summary>The primary monitor, or the first one, or null if empty.</summary>
    public static MonitorRect? Primary(List<MonitorRect> monitors)
    {
        foreach (MonitorRect m in monitors)
            if (m.IsPrimary) return m;
        return monitors.Count > 0 ? monitors[0] : null;
    }

    /// <summary>
    /// Which of the peer's monitors should receive the cursor when focus
    /// crosses <paramref name="side"/>, given the monitor
    /// <paramref name="fromMonitor"/> the cursor is leaving here:
    ///   exiting RIGHT -> peer's leftmost monitor (by virtual-desktop x)
    ///   exiting LEFT  -> peer's rightmost monitor
    ///   exiting UP/DOWN -> the peer monitor with the best horizontal
    ///                      overlap with fromMonitor; falls back to the
    ///                      peer's primary (side-by-side layouts never
    ///                      overlap, so vertical handoffs use primary).
    /// Returns the index into <paramref name="peerMonitors"/> (the peer's
    /// own published order — the index is valid on the peer).
    /// </summary>
    public static int PickLandingIndex(List<MonitorRect> peerMonitors, Core.NeighborSide side, MonitorRect? fromMonitor)
    {
        if (peerMonitors.Count == 0) return -1;

        switch (side)
        {
            case Core.NeighborSide.Right:
            {
                int best = 0;
                for (int i = 1; i < peerMonitors.Count; i++)
                    if (peerMonitors[i].Left < peerMonitors[best].Left) best = i;
                return best;
            }
            case Core.NeighborSide.Left:
            {
                int best = 0;
                for (int i = 1; i < peerMonitors.Count; i++)
                    if (peerMonitors[i].Right > peerMonitors[best].Right) best = i;
                return best;
            }
            default: // Up / Down: best horizontal overlap, else primary
            {
                if (fromMonitor is MonitorRect fm)
                {
                    int best = -1, bestOverlap = 0;
                    for (int i = 0; i < peerMonitors.Count; i++)
                    {
                        int ov = peerMonitors[i].OverlapX(fm);
                        if (ov > bestOverlap) { bestOverlap = ov; best = i; }
                    }
                    if (best >= 0) return best;
                }
                MonitorRect? prim = Primary(peerMonitors);
                if (prim is MonitorRect pm)
                {
                    for (int i = 0; i < peerMonitors.Count; i++)
                        if (pm.Equals(peerMonitors[i])) return i;
                }
                return 0;
            }
        }
    }

    /// <summary>Pixel position -> normalized 0..65535 WITHIN a monitor
    /// (clamped). This is what goes on the wire for monitor-targeted
    /// handoffs and absolute input.</summary>
    public static (int normX, int normY) NormalizeWithin(MonitorRect m, int px, int py)
    {
        int nx = (int)((long)(px - m.Left) * 65535 / Math.Max(1, m.Width));
        int ny = (int)((long)(py - m.Top) * 65535 / Math.Max(1, m.Height));
        return (Math.Clamp(nx, 0, 65535), Math.Clamp(ny, 0, 65535));
    }

    /// <summary>Normalized 0..65535 within a monitor -> pixel position
    /// (clamped into the monitor).</summary>
    public static (int px, int py) DenormalizeWithin(MonitorRect m, int normX, int normY)
    {
        int px = m.Left + (int)((long)Math.Clamp(normX, 0, 65535) * m.Width / 65535);
        int py = m.Top + (int)((long)Math.Clamp(normY, 0, 65535) * m.Height / 65535);
        return (Math.Clamp(px, m.Left, m.Right), Math.Clamp(py, m.Top, m.Bottom));
    }

    /// <summary>Which neighbor should receive focus when the cursor exits
    /// through this edge? An ALIGNED neighbor (same row/column, in the correct
    /// direction) wins; otherwise the nearest diagonal neighbor in that
    /// half-plane is the fallback, so line-, L-, and staggered grids all hand
    /// off sensibly. Null when no configured neighbor lies in that direction.</summary>
    public static NeighborConfig? PickNeighborForExit(IReadOnlyList<NeighborConfig> neighbors, NeighborSide exit,
        int selfX = 0, int selfY = 0)
    {
        NeighborConfig? best = null;
        int bestScore = int.MaxValue;
        foreach (NeighborConfig n in neighbors)
        {
            if (!n.IsConfigured) continue;
            // v2.6.7: cells may be ABSOLUTE (canonical, from the swarm roster) —
            // resolve the direction relative to MY cell. Default (0,0) keeps the
            // legacy relative-layout behavior (and the self-test fixtures) intact.
            int rx = n.GridX - selfX, ry = n.GridY - selfY;
            int fwd, lat;
            bool aligned;
            switch (exit)
            {
                case NeighborSide.Right: fwd = rx; lat = ry; aligned = lat == 0; break;
                case NeighborSide.Left: fwd = -rx; lat = ry; aligned = lat == 0; break;
                case NeighborSide.Down: fwd = ry; lat = rx; aligned = lat == 0; break;
                default: fwd = -ry; lat = rx; aligned = lat == 0; break; // Up
            }
            if (fwd <= 0) continue; // not in this half-plane at all
            // Aligned neighbors always beat diagonals; among those, nearest wins.
            int score = (aligned ? 0 : 10_000) + Math.Abs(lat) * 16 + fwd;
            if (score < bestScore) { bestScore = score; best = n; }
        }
        return best;
    }

    /// <summary>Void-edge fallback (v2.6.1): the nearest CONNECTED neighbor by
    /// manhattan cell distance (tie -> lower id), in ANY direction. Used when
    /// the exit half-plane holds no usable neighbor, so a cursor can always
    /// leave its machine for the rest of the swarm. Null when nothing is
    /// configured+connected.</summary>
    public static NeighborConfig? NearestConnectedNeighbor(
        IReadOnlyList<NeighborConfig> neighbors, uint selfId, Func<uint, bool> isConnected)
    {
        NeighborConfig? best = null;
        int bestScore = int.MaxValue;
        foreach (NeighborConfig n in neighbors)
        {
            if (!n.IsConfigured || n.MachineId == selfId || !isConnected(n.MachineId)) continue;
            int score = Math.Abs(n.GridX) + Math.Abs(n.GridY);
            if (score < bestScore || (score == bestScore && best != null && n.MachineId < best.MachineId))
            { bestScore = score; best = n; }
        }
        return best;
    }

    /// <summary>Direction-aware edge resolution (v2.6.2): which side (if any)
    /// the travel direction (dx,dy) just crossed, given which edges are hit.
    /// Movement TOWARD an edge — or zero movement clamped at it — fires; an
    /// edge hit while moving AWAY never does (the old direction-ignoring
    /// fallback re-granted focus at edges the cursor was leaving: grant storms
    /// during boundary jitter). Dominant axis decides for diagonals. Pure
    /// function; covered by self-test step31.</summary>
    public static NeighborSide? EdgeSideForTravel(int dx, int dy,
        bool rightHit, bool leftHit, bool downHit, bool upHit)
    {
        if (Math.Abs(dx) >= Math.Abs(dy))
        {
            if (dx > 0 && rightHit) return NeighborSide.Right;
            if (dx < 0 && leftHit) return NeighborSide.Left;
            if (dx == 0 && rightHit) return NeighborSide.Right;
            if (dx == 0 && leftHit) return NeighborSide.Left;
        }
        else
        {
            if (dy > 0 && downHit) return NeighborSide.Down;
            if (dy < 0 && upHit) return NeighborSide.Up;
            if (dy == 0 && downHit) return NeighborSide.Down;
            if (dy == 0 && upHit) return NeighborSide.Up;
        }
        return null;
    }
}