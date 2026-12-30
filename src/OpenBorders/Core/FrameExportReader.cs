using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace OpenBorders.Core;

/// <summary>M5 frame-export reader: consumes frames published by the MttVDD
/// virtual display driver's OpenBorders export tap. The driver maps each
/// composited surface into a named section <c>Global\OpenBorders.FrameExport.&lt;n&gt;</c>
/// (64-byte OBEX header + BGRA8/RGBA8 payload) and signals
/// <c>Global\OpenBorders.FrameExport.Ready.&lt;n&gt;</c>; this reader waits on
/// the event, copies the frame, caches the pixels, and hands fresh 24bpp
/// bitmaps to MonitorCapture as streamable "virtual monitors".
/// Every Win32 failure degrades to "no virtual monitors" — this code must
/// never break the screen path.</summary>
public sealed class FrameExportReader : IDisposable
{
    public const int MaxInstances = 8;
    public const int HeaderSize = 64;                 // 56-byte OBEX header, zero-padded
    // Test hook: SelfTest step21 points these at session-local names, because
    // a non-elevated process cannot create Global\ sections (err 5 —
    // SeCreateGlobalPrivilege; probes: Global\ event creation is exempt).
    // Production code never changes them.
    internal static string SectionPrefix = @"Global\OpenBorders.FrameExport.";
    internal static string EventPrefix = @"Global\OpenBorders.FrameExport.Ready.";
    const uint ObexMagic = 0x5845424F;                // 'O','B','E','X' little-endian
    const uint FmtBGRA8 = 87;                         // DXGI_FORMAT_B8G8R8A8_UNORM
    const uint FmtRGBA8 = 28;                         // DXGI_FORMAT_R8G8B8A8_UNORM
    const uint SyncAccess = 0x00100000;               // SYNCHRONIZE
    const uint FileMapRead = 0x0004;                  // FILE_MAP_READ
    const uint WaitObject0 = 0;                       // WAIT_OBJECT_0
    const long MaxPayloadBytes = 512L * 1024 * 1024;  // sanity cap vs corrupt headers

    /// <summary>Parsed OBEX header (mirrors ObexFrameHeader in MttVDD/Driver.h
    /// — 56 bytes, all little-endian).</summary>
    public sealed class ParseResult
    {
        public bool Ok;
        public uint Width, Height, Format, Stride, PayloadSize, ExportIndex;
        public ulong FrameNumber, QpcTimestamp, PayloadOffset;
    }

    sealed class Instance
    {
        public required int Index;
        public readonly object Lock = new();
        public byte[]? Full;         // cached section image (header + payload)
        public ParseResult? Parsed;  // parse of the cached header
        public long Frames;
        public Thread? Thread;
        public volatile bool Stop;
        public IntPtr Event = IntPtr.Zero;
        public long EventOpenedAtMs;
    }

    readonly List<Instance> _instances = new();
    readonly object _lock = new();
    bool _started;

    // ---- Win32 ----------------------------------------------------------------

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenEventW(uint desiredAccess, bool inheritHandle, string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenFileMappingW(uint desiredAccess, bool inheritHandle, string name);

    [DllImport("kernel32.dll")]
    static extern IntPtr MapViewOfFile(IntPtr fileMappingHandle, uint access, uint offsetHigh, uint offsetLow, UIntPtr numberOfBytes);

    [DllImport("kernel32.dll")]
    static extern bool UnmapViewOfFile(IntPtr baseAddress);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    // ---- Header parse + synthetic frames (self-test step20 uses these) --------

    /// <summary>Parse + validate an OBEX header. Requires the first 56 bytes;
    /// payload length is NOT checked against the buffer here.</summary>
    public static ParseResult ParseHeader(ReadOnlySpan<byte> buf)
    {
        ParseResult r = new();
        if (buf.Length < 56) return r;
        if (BinaryPrimitives.ReadUInt32LittleEndian(buf) != ObexMagic) return r;
        if (BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(4)) != 1) return r;   // version
        r.Width = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(8));
        r.Height = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(12));
        r.Format = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(16));
        r.Stride = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(20));
        r.FrameNumber = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(24));
        r.QpcTimestamp = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(32));
        r.PayloadOffset = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(40));
        r.PayloadSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(48));
        r.ExportIndex = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(52));
        if (r.Width == 0 || r.Height == 0) return r;
        if (r.Format != FmtBGRA8 && r.Format != FmtRGBA8) return r;
        if (r.PayloadOffset != HeaderSize) return r;
        if (r.Stride != r.Width * 4) return r;
        if ((long)r.PayloadSize != (long)r.Width * r.Height * 4) return r;
        if ((long)HeaderSize + (long)r.PayloadSize > MaxPayloadBytes) return r;
        r.Ok = true;
        return r;
    }

    /// <summary>Parse a FULL section image (header + payload) with length
    /// validation. Anything malformed comes back with Ok=false.</summary>
    public static ParseResult ParseObex(byte[] fullSection)
    {
        ParseResult r = ParseHeader(fullSection);
        if (!r.Ok) return r;
        if (fullSection.Length < (int)(r.PayloadOffset + r.PayloadSize)) return new ParseResult();
        return r;
    }

    /// <summary>Convert a cached OBEX section image (BGRA8/RGBA8) into a fresh
    /// 24bpp bitmap. Format24bppRgb stores bytes B,G,R — B8G8R8A8 maps through
    /// directly (alpha dropped), R8G8B8A8 needs the channel swap.</summary>
    public static Bitmap ToBitmap24(byte[] section, ParseResult p)
    {
        int w = (int)p.Width, h = (int)p.Height;
        Bitmap bmp = new(w, h, PixelFormat.Format24bppRgb);
        BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            int payloadOff = (int)p.PayloadOffset;
            byte[] srcRow = new byte[p.Stride];
            byte[] dstRow = new byte[w * 3];
            for (int y = 0; y < h; y++)
            {
                int srcOff = payloadOff + y * (int)p.Stride;
                if (srcOff + (int)p.Stride > section.Length) break;
                Array.Copy(section, srcOff, srcRow, 0, (int)p.Stride);
                if (p.Format == FmtBGRA8)   // memory B,G,R,A -> 24bpp B,G,R
                {
                    for (int x = 0; x < w; x++)
                    {
                        dstRow[3 * x] = srcRow[4 * x];
                        dstRow[3 * x + 1] = srcRow[4 * x + 1];
                        dstRow[3 * x + 2] = srcRow[4 * x + 2];
                    }
                }
                else                        // memory R,G,B,A -> 24bpp B,G,R (swap)
                {
                    for (int x = 0; x < w; x++)
                    {
                        dstRow[3 * x] = srcRow[4 * x + 2];
                        dstRow[3 * x + 1] = srcRow[4 * x + 1];
                        dstRow[3 * x + 2] = srcRow[4 * x];
                    }
                }
                Marshal.Copy(dstRow, 0, IntPtr.Add(d.Scan0, y * d.Stride), dstRow.Length);
            }
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
        finally
        {
            try { bmp.UnlockBits(d); } catch { }
        }
        return bmp;
    }

    /// <summary>Build a synthetic OBEX section image (header + seeded pixel
    /// pattern). B8G8R8A8 stores B,G,R,A; R8G8B8A8 stores R,G,B,A — both with
    /// the same seed math, so a correct converter yields identical 24bpp
    /// output for either format.</summary>
    public static byte[] BuildSyntheticFrame(int w, int h, uint format, byte seed)
    {
        uint payloadSize = (uint)(w * h * 4);
        byte[] buf = new byte[HeaderSize + payloadSize];
        WriteU32(buf, 0, ObexMagic);
        WriteU32(buf, 4, 1);                       // version
        WriteU32(buf, 8, (uint)w);
        WriteU32(buf, 12, (uint)h);
        WriteU32(buf, 16, format);
        WriteU32(buf, 20, (uint)(w * 4));          // stride
        WriteU64(buf, 24, 42);                     // frameNumber
        WriteU64(buf, 32, 123456789);              // qpcTimestamp
        WriteU64(buf, 40, HeaderSize);             // payloadOffset
        WriteU32(buf, 48, payloadSize);
        WriteU32(buf, 52, 0);                      // exportIndex
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = HeaderSize + (y * w + x) * 4;
                byte b = (byte)(seed + x), g = (byte)(seed * 2 + y), r = (byte)(seed * 3 + x * y);
                if (format == FmtBGRA8) { buf[o] = b; buf[o + 1] = g; buf[o + 2] = r; }
                else                    { buf[o] = r; buf[o + 1] = g; buf[o + 2] = b; }
                buf[o + 3] = 255;
            }
        return buf;
    }

    static void WriteU32(byte[] b, int o, uint v) => BitConverter.GetBytes(v).CopyTo(b, o);
    static void WriteU64(byte[] b, int o, ulong v) => BitConverter.GetBytes(v).CopyTo(b, o);

    // ---- Lifecycle -------------------------------------------------------------

    /// <summary>Probe for export instances and start a reader thread for each
    /// that exists. Safe to call repeatedly; failures are silent by design.</summary>
    public void EnsureStarted()
    {
        lock (_lock)
        {
            if (_started) return;
            _started = true;
            for (int i = 0; i < MaxInstances; i++)
            {
                IntPtr h = OpenEventW(SyncAccess, false, EventPrefix + i);
                if (h == IntPtr.Zero) continue;   // no driver instance at this index
                Instance inst = new() { Index = i, Event = h, EventOpenedAtMs = Environment.TickCount64 };
                ReadSectionNow(inst);             // pick up an already-exported frame, if any
                inst.Thread = new Thread(() => RunLoop(inst)) { IsBackground = true, Name = "FrameExport." + i };
                inst.Thread.Start();
                _instances.Add(inst);
            }
        }
    }

    /// <summary>Virtual monitors currently exporting frames: (exportIndex,
    /// width, height, framesReceived). Empty until the first frame lands.</summary>
    public List<(int Index, int Width, int Height, long Frames)> DetectedMonitors()
    {
        List<(int Index, int Width, int Height, long Frames)> list = new();
        lock (_lock)
        {
            foreach (Instance inst in _instances)
            {
                lock (inst.Lock)
                    if (inst.Full != null && inst.Parsed != null)
                        list.Add((inst.Index, (int)inst.Parsed.Width, (int)inst.Parsed.Height, inst.Frames));
            }
        }
        return list;
    }

    /// <summary>Fresh 24bpp bitmap of the most recent frame for the given
    /// export index (null when nothing has been exported yet). The caller —
    /// MonitorCapture — owns and disposes it.</summary>
    public Bitmap? GrabLatest(int exportIndex)
    {
        lock (_lock)
        {
            Instance? inst = null;
            foreach (Instance c in _instances)
                if (c.Index == exportIndex) { inst = c; break; }
            if (inst == null) return null;
            lock (inst.Lock)
            {
                if (inst.Full == null || inst.Parsed == null) return null;
                return ToBitmap24(inst.Full, inst.Parsed);
            }
        }
    }

    public void Dispose()
    {
        List<Instance> snap;
        lock (_lock)
        {
            snap = new List<Instance>(_instances);
            _instances.Clear();
            _started = false;
        }
        foreach (Instance inst in snap)
        {
            inst.Stop = true;
            try { inst.Thread?.Join(500); } catch { }
            if (inst.Event != IntPtr.Zero) { CloseHandle(inst.Event); inst.Event = IntPtr.Zero; }
        }
    }

    // ---- Reader thread ----------------------------------------------------------

    void RunLoop(Instance inst)
    {
        while (!inst.Stop)
        {
            // The driver (re)creates its named event on restart — re-open every 10 s.
            if (Environment.TickCount64 - inst.EventOpenedAtMs > 10_000)
            {
                IntPtr h = OpenEventW(SyncAccess, false, EventPrefix + inst.Index);
                inst.EventOpenedAtMs = Environment.TickCount64;
                if (h != IntPtr.Zero)
                {
                    if (inst.Event != IntPtr.Zero) CloseHandle(inst.Event);
                    inst.Event = h;
                }
            }
            if (inst.Event == IntPtr.Zero) { Thread.Sleep(100); continue; }
            if (WaitForSingleObject(inst.Event, 100) != WaitObject0) continue;
            ReadSectionNow(inst);
        }
    }

    bool ReadSectionNow(Instance inst)
    {
        IntPtr hMap = OpenFileMappingW(FileMapRead, false, SectionPrefix + inst.Index);
        if (hMap == IntPtr.Zero) return false;    // section not (yet) created
        IntPtr view = MapViewOfFile(hMap, FileMapRead, 0, 0, UIntPtr.Zero);
        if (view == IntPtr.Zero) { CloseHandle(hMap); return false; }
        try
        {
            byte[] head = new byte[HeaderSize];
            Marshal.Copy(view, head, 0, HeaderSize);
            ParseResult p = ParseHeader(head);
            if (!p.Ok) return false;
            long total = HeaderSize + (long)p.PayloadSize;
            if (total > MaxPayloadBytes) return false;
            byte[] full = new byte[total];
            Array.Copy(head, full, HeaderSize);
            Marshal.Copy(IntPtr.Add(view, HeaderSize), full, HeaderSize, (int)p.PayloadSize);
            lock (inst.Lock)
            {
                inst.Full = full;
                inst.Parsed = p;
                inst.Frames++;
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { UnmapViewOfFile(view); } catch { }
            try { CloseHandle(hMap); } catch { }
        }
    }
}
