namespace OpenBorders.Core;

/// <summary>One edge's warp-zone band (v2.1). When enabled, the cursor only
/// crosses to the neighbor machine inside this band ALONG the edge; elsewhere
/// the edge is a hard stop. Landing can mirror the cursor position (default),
/// center on the target monitor, or hit a custom percentage point.</summary>
public sealed class WarpZone
{
    public NeighborSide Side { get; set; }
    public bool Enabled { get; set; }

    /// <summary>Band start, % along the edge (0..100).</summary>
    public int StartPct { get; set; } = 25;

    /// <summary>Band end, % along the edge.</summary>
    public int EndPct { get; set; } = 75;

    /// <summary>0 = mirror the cursor position (default), 1 = target-monitor
    /// center, 2 = custom percentage point of the target monitor.</summary>
    public int DestMode { get; set; }

    /// <summary>Custom landing X, % of the target monitor (DestMode 2).</summary>
    public int DestXPct { get; set; } = 50;

    /// <summary>Custom landing Y, % of the target monitor (DestMode 2).</summary>
    public int DestYPct { get; set; } = 50;

    public WarpZone Clone() => new()
    {
        Side = Side,
        Enabled = Enabled,
        StartPct = StartPct,
        EndPct = EndPct,
        DestMode = DestMode,
        DestXPct = DestXPct,
        DestYPct = DestYPct,
    };
}

/// <summary>Pure warp-zone math — unit-covered by self-test step 17.</summary>
public static class WarpZoneLogic
{
    /// <summary>Is an edge-touching cursor point inside this zone's along-edge
    /// band? For Left/Right sides the band runs along Y; for Up/Down along X.
    /// Percentages are relative to the virtual-desktop edge span.</summary>
    public static bool InZone(WarpZone z, NeighborSide side, int x, int y,
        int dLeft, int dTop, int dRight, int dBottom)
    {
        (int pos, int min, int max) = side is NeighborSide.Right or NeighborSide.Left
            ? (y, dTop, dBottom)
            : (x, dLeft, dRight);
        int span = Math.Max(1, max - min);
        int pct = (pos - min) * 100 / span;
        int lo = Math.Min(z.StartPct, z.EndPct);
        int hi = Math.Max(z.StartPct, z.EndPct);
        return pct >= lo && pct <= hi;
    }

    /// <summary>Override the mirror landing ratios when the zone defines a
    /// landing mode. Ratios are 0..65535 fractions of the TARGET monitor.</summary>
    public static void ApplyLanding(WarpZone z, ref int ratioX, ref int ratioY)
    {
        switch (z.DestMode)
        {
            case 1: // center of the landing monitor
                ratioX = 32768;
                ratioY = 32768;
                break;
            case 2: // custom percentage point
                ratioX = Math.Clamp(z.DestXPct, 0, 100) * 65535 / 100;
                ratioY = Math.Clamp(z.DestYPct, 0, 100) * 65535 / 100;
                break;
            default: // mirror — leave the computed ratios alone
                break;
        }
    }
}