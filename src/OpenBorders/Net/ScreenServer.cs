using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using OpenBorders.Core;
using OpenBorders.Input;
using OpenBorders.Protocol;

namespace OpenBorders.Net;

/// <summary>
/// Virtual screens — host side. A sideband TCP listener (grid port + 102)
/// that streams one selected local monitor to any peer that proves possession
/// of the grid key. Deliberately OFF the mesh link: video traffic must never
/// add latency to input handoff, so it gets its own socket and its own port.
///
/// Wire (every payload is AES-256-GCM via CryptoSession, key = PBKDF2(grid
/// key) — the same trust root as the mesh; all lengths are u32 LE):
///   C→S hello: len | Enc([u8 ver=1][u32 machineId], aad "ob-screen-hello")
///   S→C ack:   len | Enc(monitor list JSON,         aad "ob-screen-ack")
///   C→S cmd:   len | Enc(cmd,                       aad "ob-screen-cmd")
///              cmd: 0=quit | 1=view + u32 monitorIndex | 2=stop
///   S→C frame: len | Enc(jpeg,                      aad "ob-screen-frame")
///
/// The encrypted hello is the auth gate: a peer without the grid key gets
/// nothing — not even the monitor list. v1 scope: one capture task per
/// viewer connection (dedupe is a later optimization), GDI CopyFromScreen
/// at ~20 fps, JPEG quality 65, view-only (no input passthrough).
/// </summary>
public sealed class ScreenServer : IDisposable
{
    /// <summary>Sideband port rule: grid port + 102 (15200 → 15302).</summary>
    public static int PortFor(int gridPort) => gridPort + 102;

    const byte ProtocolVer = 1;
    const long JpegQuality = 65;
    const int TargetFps = 20;
    const int MaxCmdLen = 4096;

    static readonly byte[] AadHello = "ob-screen-hello"u8.ToArray();
    static readonly byte[] AadAck = "ob-screen-ack"u8.ToArray();
    static readonly byte[] AadCmd = "ob-screen-cmd"u8.ToArray();
    static readonly byte[] AadFrame = "ob-screen-frame"u8.ToArray();

    static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    readonly AppConfig _cfg;
    readonly CryptoSession _crypto;
    TcpListener? _listener;
    CancellationTokenSource? _cts;
    readonly List<TcpClient> _clients = new();
    readonly object _clientsLock = new();

    /// <summary>Optional log sink (Session wires this into the app log).</summary>
    public event Action<string>? StatusMessage;

    /// <summary>Fires for every injected input event (diagnostics + self-test).</summary>
    public event Action<string>? InputInjected;

    public ScreenServer(AppConfig cfg)
    {
        _cfg = cfg;
        _crypto = new CryptoSession(CryptoSession.DeriveKey(cfg.Key));
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, PortFor(_cfg.Port));
        _listener.Server.ExclusiveAddressUse = false;
        _listener.Start();
        Task.Run(AcceptLoop);
        StatusMessage?.Invoke($"screen server listening on port {PortFor(_cfg.Port)}");
    }

    void AcceptLoop()
    {
        while (_cts != null && !_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = _listener!.AcceptTcpClient(); }
            catch { return; } // listener stopped
            lock (_clientsLock) _clients.Add(tcp);
            Task.Run(() => HandleClient(tcp));
        }
    }

    void HandleClient(TcpClient tcp)
    {
        object sendLock = new();
        CancellationTokenSource? capCts = null;
        int viewMonitor = -1;  // monitor this peer is viewing (input target); -1 = none
        bool gotInput = false; // peer sent input? (governs release-on-disconnect)
        try
        {
            tcp.NoDelay = true;
            NetworkStream ns = tcp.GetStream();
            ns.ReadTimeout = 10_000;

            // ---- hello: encrypted machineId — proves key possession before
            //      any information (even the monitor list) leaves this box.
            int hlen = BitConverter.ToInt32(ReadExact(ns, 4), 0);
            if (hlen <= 0 || hlen > MaxCmdLen) return;
            byte[]? hello = _crypto.Decrypt(ReadExact(ns, hlen), AadHello);
            if (hello == null || hello.Length < 5 || hello[0] != ProtocolVer)
            {
                StatusMessage?.Invoke("screen: connection refused — peer could not prove the grid key");
                return;
            }
            uint peerId = BitConverter.ToUInt32(hello, 1);

            // ---- ack: our monitor list (encrypted).
            List<MonitorRect> mons = MonitorTopology.GetLocalMonitors();
            var payload = mons.Select((m, i) => new
            {
                index = i, left = m.Left, top = m.Top,
                width = m.Width, height = m.Height, primary = m.IsPrimary,
            }).ToList();
            byte[] ack = _crypto.Encrypt(JsonSerializer.SerializeToUtf8Bytes(payload), AadAck);
            lock (sendLock)
            {
                WriteLen(ns, ack.Length);
                ns.Write(ack, 0, ack.Length);
            }
            StatusMessage?.Invoke($"screen: machine {peerId} connected ({mons.Count} monitor(s) published)");

            // ---- command loop.
            ns.ReadTimeout = Timeout.Infinite;
            while (_cts != null && !_cts.IsCancellationRequested)
            {
                int clen = BitConverter.ToInt32(ReadExact(ns, 4), 0);
                if (clen <= 0 || clen > MaxCmdLen) break;
                byte[]? cmd = _crypto.Decrypt(ReadExact(ns, clen), AadCmd);
                if (cmd == null || cmd.Length < 1) break; // wrong key / tamper / desync
                byte kind = cmd[0];
                if (kind == 0) break; // quit
                if (kind == 2) { capCts?.Cancel(); capCts = null; continue; } // stop viewing
                if (kind == 1 && cmd.Length >= 5)
                {
                    int mi = BitConverter.ToInt32(cmd, 1);
                    viewMonitor = mi;
                    capCts?.Cancel();
                    capCts = new CancellationTokenSource();
                    CancellationToken inner = capCts.Token;
                    _ = Task.Run(() => CaptureLoop(tcp, ns, mi, inner, sendLock));
                }

                // ---- input passthrough (phase 2: click-to-control).
                // Injected with the OBMK echo marker, so this machine's own
                // hooks let these through WITHOUT edge handoff or re-forwarding
                // — controlling a remote screen never yanks focus around.
                if (kind == 7) // release all buttons/modifiers (stuck-key safety)
                {
                    Injector.ReleaseAll();
                    gotInput = true;
                    InputInjected?.Invoke("release");
                    continue;
                }
                if (kind >= 3 && kind <= 6)
                {
                    if (viewMonitor < 0 || viewMonitor >= mons.Count) continue; // no active view: ignore
                    gotInput = true;
                    MonitorRect target = mons[viewMonitor];
                    switch (kind)
                    {
                        case 3 when cmd.Length >= 5: // move: normalized 0..65535 within the viewed monitor
                            {
                                ushort xn = BitConverter.ToUInt16(cmd, 1);
                                ushort yn = BitConverter.ToUInt16(cmd, 3);
                                (int px, int py) = MonitorTopology.DenormalizeWithin(target, xn, yn);
                                Native.RECT v = Native.GetVirtualDesktopBounds();
                                int nvx = (int)((long)(px - v.left) * 65535 / Math.Max(1, v.right - v.left));
                                int nvy = (int)((long)(py - v.top) * 65535 / Math.Max(1, v.bottom - v.top));
                                Injector.MoveAbsolute(nvx, nvy);
                                InputInjected?.Invoke("move");
                                break;
                            }
                        case 4 when cmd.Length >= 3: // button: 0=left 1=right 2=middle
                            {
                                byte btn = cmd[1];
                                bool down = cmd[2] != 0;
                                bool ok = btn switch
                                {
                                    0 => down ? Injector.LeftDown() : Injector.LeftUp(),
                                    1 => down ? Injector.RightDown() : Injector.RightUp(),
                                    2 => down ? Injector.MiddleDown() : Injector.MiddleUp(),
                                    _ => false,
                                };
                                string btxt = down ? "down" : "up";
                                if (ok) InputInjected?.Invoke($"button {btn} {btxt}");
                                break;
                            }
                        case 5 when cmd.Length >= 3: // wheel (±120 per notch)
                            {
                                short delta = BitConverter.ToInt16(cmd, 1);
                                Injector.Wheel(delta);
                                InputInjected?.Invoke($"wheel {delta}");
                                break;
                            }
                        case 6 when cmd.Length >= 8: // key: vk, scan, flags (bit0 up, bit1 extended)
                            {
                                int vk = BitConverter.ToInt32(cmd, 1);
                                ushort scan = BitConverter.ToUInt16(cmd, 5);
                                byte kf = cmd[7];
                                int flags = (kf & 1) != 0 ? (int)Native.KEYEVENTF_KEYUP : 0;
                                if ((kf & 2) != 0) flags |= (int)Native.KEYEVENTF_EXTENDEDKEY;
                                Injector.Key(vk, scan, flags);
                                string ktxt = (kf & 1) != 0 ? "up" : "down";
                                InputInjected?.Invoke($"key {vk} {ktxt}");
                                break;
                            }
                    }
                }
            }
        }
        catch { /* peer vanished / timed out / disposed — normal */ }
        finally
        {
            capCts?.Cancel();
            // Stuck-key safety (same rule as mesh handoff): if this peer sent
            // input, release buttons/modifiers so a vanished viewer can't
            // leave the host holding a click or Ctrl.
            if (gotInput) { try { Injector.ReleaseAll(); } catch { } }
            try { tcp.Close(); } catch { }
            lock (_clientsLock) _clients.Remove(tcp);
        }
    }

    void CaptureLoop(TcpClient tcp, NetworkStream ns, int monitorIndex, CancellationToken ct, object sendLock)
    {
        List<MonitorRect> mons = MonitorTopology.GetLocalMonitors();
        if (monitorIndex < 0 || monitorIndex >= mons.Count) return;
        MonitorRect m = mons[monitorIndex];
        int w = Math.Max(16, m.Width), h = Math.Max(16, m.Height);
        long frameMs = 1000 / TargetFps;

        using Bitmap bmp = new(w, h, PixelFormat.Format24bppRgb);
        using EncoderParameters ep = JpegParams();
        Stopwatch sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            long t0 = sw.ElapsedMilliseconds;
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(m.Left, m.Top, 0, 0, bmp.Size);
                byte[] jpeg;
                using (MemoryStream ms = new())
                {
                    bmp.Save(ms, JpegCodec, ep);
                    jpeg = ms.ToArray();
                }
                byte[] blob = _crypto.Encrypt(jpeg, AadFrame);
                lock (sendLock)
                {
                    WriteLen(ns, blob.Length);
                    ns.Write(blob, 0, blob.Length);
                }
            }
            catch { return; } // stream broke or capture failed — the viewer notices

            long elapsed = sw.ElapsedMilliseconds - t0;
            int delay = (int)Math.Max(1, frameMs - elapsed);
            try { Task.Delay(delay, ct).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { return; }
        }
    }

    static EncoderParameters JpegParams()
    {
        EncoderParameters ep = new(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
        return ep;
    }

    static void WriteLen(NetworkStream ns, int len)
    {
        byte[] b = BitConverter.GetBytes(len);
        ns.Write(b, 0, 4);
    }

    static byte[] ReadExact(NetworkStream ns, int n)
    {
        byte[] buf = new byte[n];
        int off = 0;
        while (off < n)
        {
            int r = ns.Read(buf, off, n - off);
            if (r <= 0) throw new EndOfStreamException($"connection closed after {off}/{n} bytes");
            off += r;
        }
        return buf;
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        lock (_clientsLock)
        {
            foreach (TcpClient c in _clients)
                try { c.Close(); } catch { }
            _clients.Clear();
        }
    }
}