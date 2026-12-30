namespace OpenBorders.Net;

/// <summary>Applies a delta frame (dirty rects + their JPEGs) to a canvas
/// bitmap in place — the viewer-side half of dirty-rect streaming. Runs on
/// the receive thread under the caller's lock; the canvas must be the size
/// the server composed against.</summary>
public static class FrameCombiner
{
    public static void Apply(Bitmap canvas, IReadOnlyList<(Rectangle Rect, byte[] Jpeg)> deltas)
    {
        using Graphics g = Graphics.FromImage(canvas);
        foreach ((Rectangle rect, byte[] jpeg) in deltas)
        {
            if (rect.Width <= 0 || rect.Height <= 0) continue;
            using MemoryStream ms = new(jpeg);
            using Image img = Image.FromStream(ms);
            g.DrawImage(img, rect.Location);
        }
    }
}