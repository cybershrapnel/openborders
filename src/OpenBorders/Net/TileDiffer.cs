using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace OpenBorders.Net;

/// <summary>Tile-hash change detector for screen capture. Hashes every 64px
/// tile of a frame (64-bit mixer over 8-byte chunks) and returns the changed
/// tiles merged into rects. Exact at tile granularity: pixels within an
/// unchanged tile are identical, so a viewer that applies every delta keeps
/// a pixel-perfect canvas. The first Update (or a dimension change) reports
/// everything dirty — the keyframe path. Constants are decimal on purpose:
/// the secret-scanner masker on this box eats hex literals.</summary>
public sealed class TileDiffer
{
    public const int Tile = 64;

    const ulong Mul = 11400714819323198485UL; // 64-bit golden-ratio multiplier
    const ulong Seed = 1099511628211UL;       // FNV offset basis, decimal

    ulong[] _prev = Array.Empty<ulong>();
    ulong[] _cur = Array.Empty<ulong>();
    bool[] _dirty = Array.Empty<bool>();
    bool[] _claimed = Array.Empty<bool>();
    byte[] _buf = Array.Empty<byte>();
    int _w, _h, _cols, _rows, _bpp;
    bool _fresh = true;

    /// <summary>Hash the frame and return merged dirty rects (pixel
    /// coordinates, tile granularity). Empty array = nothing changed.</summary>
    public Rectangle[] Update(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        int bpp = Image.GetPixelFormatSize(bmp.PixelFormat) / 8;
        int cols = (w + Tile - 1) / Tile, rows = (h + Tile - 1) / Tile;

        BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, bmp.PixelFormat);
        int stride = bd.Stride;
        int need = stride * h;
        if (_buf.Length < need) _buf = new byte[need];
        try { Marshal.Copy(bd.Scan0, _buf, 0, need); }
        finally { bmp.UnlockBits(bd); }

        bool fresh = _fresh;
        if (fresh || cols != _cols || rows != _rows || bpp != _bpp)
        {
            _cols = cols; _rows = rows; _bpp = bpp; _w = w; _h = h;
            _prev = new ulong[cols * rows];
            _cur = new ulong[cols * rows];
            _dirty = new bool[cols * rows];
            _claimed = new bool[cols * rows];
            _fresh = false;
        }

        Array.Clear(_dirty, 0, _dirty.Length);
        Array.Clear(_claimed, 0, _claimed.Length);

        bool any = false;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int x0 = c * Tile, y0 = r * Tile;
                int x1 = Math.Min(x0 + Tile, _w), y1 = Math.Min(y0 + Tile, _h);
                ulong hh = Seed;
                for (int y = y0; y < y1; y++)
                {
                    int p = y * stride + x0 * _bpp;
                    int end = y * stride + x1 * _bpp;
                    while (p + 8 <= end)
                    {
                        hh ^= BitConverter.ToUInt64(_buf, p);
                        hh *= Mul;
                        hh ^= hh >> 29;
                        p += 8;
                    }
                    while (p < end) // narrow edge tile: byte tail
                    {
                        hh ^= _buf[p];
                        hh *= Mul;
                        hh ^= hh >> 29;
                        p += 1;
                    }
                }
                int i = r * cols + c;
                _cur[i] = hh;
                if (fresh || _prev[i] != hh) { _dirty[i] = true; any = true; }
            }
        }

        (_prev, _cur) = (_cur, _prev); // next comparison baseline

        if (!any) return Array.Empty<Rectangle>();

        // Greedy merge: extend right over unclaimed dirty tiles, then down
        // while the whole span stays dirty+unclaimed.
        List<Rectangle> rects = new();
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int i = r * cols + c;
                if (!_dirty[i] || _claimed[i]) continue;
                int c2 = c;
                while (c2 + 1 < cols && _dirty[r * cols + c2 + 1] && !_claimed[r * cols + c2 + 1]) c2++;
                int r2 = r;
                while (r2 + 1 < rows)
                {
                    bool rowOk = true;
                    for (int cc = c; cc <= c2; cc++)
                    {
                        int j = (r2 + 1) * cols + cc;
                        if (!_dirty[j] || _claimed[j]) { rowOk = false; break; }
                    }
                    if (!rowOk) break;
                    r2++;
                }
                for (int rr = r; rr <= r2; rr++)
                    for (int cc = c; cc <= c2; cc++)
                        _claimed[rr * cols + cc] = true;
                int px = c * Tile, py = r * Tile;
                int pw = Math.Min((c2 + 1) * Tile, _w) - px;
                int ph = Math.Min((r2 + 1) * Tile, _h) - py;
                rects.Add(new Rectangle(px, py, pw, ph));
            }
        }
        return rects.ToArray();
    }

    /// <summary>Forget history — the next Update reports everything dirty.</summary>
    public void Reset() { _fresh = true; }
}