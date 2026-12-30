using System.Drawing.Imaging;
using OpenBorders.Input;

namespace OpenBorders.Net;

/// <summary>One capture loop per physical monitor, shared by every viewer
/// watching that monitor (the old "dedupe is a later optimization"). Per
/// frame: nothing changed → skip entirely (no encode, no send); small change
/// → delta frame (only the dirty rects as JPEGs); large change or a viewer
/// joining → full keyframe. A joining viewer always gets a keyframe first,
/// so every canvas starts from a complete picture. TCP + AEAD is reliable
/// and tamper-evident, so applied deltas keep a canvas exact — no periodic
/// refresh needed.</summary>
public sealed class MonitorCapture : IDisposable
{
    public const int MaxDeltaRects = 24;    // more dirty rects than this → keyframe
    const double KeyframeAreaRatio = 0.6;   // dirty area above this → keyframe

    sealed class Viewer
    {
        public readonly int Id;
        public readonly Action<byte[]> Send;
        public volatile bool Dead;
        public Viewer(int id, Action<byte[]> send) { Id = id; Send = send; }
    }

    readonly int _monitorIndex;
    readonly MonitorRect _m;
    readonly Func<Bitmap>? _captureOverride; // self-test: synthetic frames
    readonly TileDiffer _differ = new();
    readonly List<Viewer> _viewers = new();
    readonly object _viewersLock = new();

    CancellationTokenSource? _cts;
    Task? _task;
    bool _forceKeyframe;
    Bitmap? _bmp; // reused capture target (loop thread only)
    long _framesSent, _framesSkipped, _bytesSent;

    public long FramesSent => Interlocked.Read(ref _framesSent);
    public long FramesSkipped => Interlocked.Read(ref _framesSkipped);
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public int MonitorIndex => _monitorIndex;
    public int ViewerCount { get { lock (_viewersLock) return _viewers.Count; } }

    public MonitorCapture(int monitorIndex, MonitorRect m, Func<Bitmap>? captureOverride = null)
    {
        _monitorIndex = monitorIndex;
        _m = m;
        _captureOverride = captureOverride;
    }

    /// <summary>Attach a viewer; its first frame is always a keyframe.</summary>
    public void AddViewer(int id, Action<byte[]> send)
    {
        lock (_viewersLock)
        {
            _viewers.Add(new Viewer(id, send));
            _forceKeyframe = true;
            EnsureRunning();
        }
    }

    /// <summary>Detach a viewer; stops the loop when the last one leaves.</summary>
    public void RemoveViewer(int id)
    {
        bool stop = false;
        lock (_viewersLock)
        {
            _viewers.RemoveAll(v => v.Id == id);
            stop = _viewers.Count == 0;
        }
        if (stop) StopLoop();
    }

    void EnsureRunning()
    {
        if (_cts != null && !_cts.IsCancellationRequested && _task != null && !_task.IsCompleted) return;
        try { _cts?.Cancel(); } catch { }
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        _task = Task.Run(() => Loop(ct));
    }

    void StopLoop()
    {
        CancellationTokenSource? cts = _cts;
        _cts = null;
        try { cts?.Cancel(); } catch { }
        try { _task?.Wait(2000); } catch { }
        _task = null;
    }

    void Loop(CancellationToken ct)
    {
        int w = Math.Max(16, _m.Width), h = Math.Max(16, _m.Height);
        long frameMs = 1000 / ScreenServer.TargetFps;
        if (_captureOverride == null)
            _bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);

        while (!ct.IsCancellationRequested)
        {
            long t0 = Environment.TickCount64;
            Bitmap? bmp;
            try
            {
                if (_captureOverride != null) bmp = _captureOverride();
                else
                {
                    bmp = _bmp!;
                    using Graphics g = Graphics.FromImage(bmp);
                    g.CopyFromScreen(_m.Left, _m.Top, 0, 0, bmp.Size);
                }
            }
            catch { return; } // capture failed (monitor gone) — the loop ends

            Viewer[] snapshot;
            byte[]? payload = null;
            bool skip = false;
            try
            {
                Rectangle[] dirty = _differ.Update(bmp);
                lock (_viewersLock)
                {
                    _viewers.RemoveAll(v => v.Dead);
                    if (_viewers.Count == 0) return; // last viewer died — next AddViewer restarts
                    if (_forceKeyframe) { payload = KeyframePayload(bmp); _forceKeyframe = false; }
                    else if (dirty.Length == 0) skip = true;
                    else
                    {
                        double area = 0;
                        foreach (Rectangle r in dirty) area += (double)r.Width * r.Height;
                        if (dirty.Length > MaxDeltaRects || area / ((double)w * h) > KeyframeAreaRatio)
                            payload = KeyframePayload(bmp);
                        else
                            payload = DeltaPayload(bmp, dirty);
                    }
                    snapshot = _viewers.ToArray();
                }
            }
            finally
            {
                if (_captureOverride != null) bmp?.Dispose(); // synthetic frame — done with it
            }

            if (skip) Interlocked.Increment(ref _framesSkipped);
            else if (payload != null)
            {
                Interlocked.Increment(ref _framesSent);
                Interlocked.Add(ref _bytesSent, payload.Length);
                foreach (Viewer v in snapshot)
                {
                    try { v.Send(payload); }
                    catch { v.Dead = true; } // stream died — swept next iteration
                }
            }

            long elapsed = Environment.TickCount64 - t0;
            int delay = (int)Math.Max(1, frameMs - elapsed);
            try { Task.Delay(delay, ct).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Keyframe payload: [0][jpeg].</summary>
    byte[] KeyframePayload(Bitmap bmp)
    {
        byte[] jpeg = EncodeJpeg(bmp);
        byte[] payload = new byte[1 + jpeg.Length];
        payload[0] = 0;
        jpeg.CopyTo(payload, 1);
        return payload;
    }

    /// <summary>Delta payload: [1][u16 n] then per rect
    /// [i16 x][i16 y][u16 w][u16 h][u32 jpegLen][jpeg].</summary>
    byte[] DeltaPayload(Bitmap bmp, Rectangle[] rects)
    {
        var parts = new List<(Rectangle Rect, byte[] Jpeg)>();
        foreach (Rectangle raw in rects)
        {
            Rectangle r = Rectangle.Intersect(raw, new Rectangle(0, 0, bmp.Width, bmp.Height));
            if (r.Width <= 0 || r.Height <= 0) continue;
            using Bitmap crop = new(r.Width, r.Height, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(crop))
                g.DrawImage(bmp, new Rectangle(0, 0, r.Width, r.Height), r, GraphicsUnit.Pixel);
            parts.Add((r, EncodeJpeg(crop)));
        }
        using MemoryStream body = new();
        BinaryWriter bw = new(body, System.Text.Encoding.UTF8, true);
        bw.Write((ushort)parts.Count);
        foreach ((Rectangle r, byte[] jpeg) in parts)
        {
            bw.Write((short)r.X);
            bw.Write((short)r.Y);
            bw.Write((ushort)r.Width);
            bw.Write((ushort)r.Height);
            bw.Write((uint)jpeg.Length);
            bw.Write(jpeg);
        }
        bw.Flush();
        byte[] b = body.ToArray();
        byte[] payload = new byte[1 + b.Length];
        payload[0] = 1;
        b.CopyTo(payload, 1);
        return payload;
    }

    static byte[] EncodeJpeg(Bitmap bmp)
    {
        using MemoryStream ms = new();
        using EncoderParameters ep = ScreenServer.JpegParams();
        bmp.Save(ms, ScreenServer.JpegCodec, ep);
        return ms.ToArray();
    }

    public void Dispose()
    {
        lock (_viewersLock) _viewers.Clear();
        StopLoop();
        _bmp?.Dispose();
        _bmp = null;
    }
}