using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenBorders.Protocol;

namespace OpenBorders.Net;

/// <summary>
/// Virtual screens — viewer side. Connects to a peer's screen sideband port
/// (their grid port + 102), proves possession of the shared grid key with an
/// encrypted hello, and delivers decrypted JPEG frames as they arrive.
///
/// Frame/Event threading: Frame and Closed fire on the internal receive
/// thread — UI consumers must marshal to their own thread.
/// </summary>
public sealed class ScreenClient : IDisposable
{
    public readonly record struct MonitorInfo(int Index, int Width, int Height, bool IsPrimary);

    /// <summary>A decrypted JPEG frame arrived (receive thread).</summary>
    public event Action<byte[]>? Frame;
    /// <summary>Fatal stream problem: peer closed, auth failure, tamper.</summary>
    public event Action<string>? Closed;

    static readonly byte[] AadHello = "ob-screen-hello"u8.ToArray();
    static readonly byte[] AadAck = "ob-screen-ack"u8.ToArray();
    static readonly byte[] AadCmd = "ob-screen-cmd"u8.ToArray();
    static readonly byte[] AadFrame = "ob-screen-frame"u8.ToArray();
    const int MaxFrameLen = 8 * 1024 * 1024;

    readonly string _host;
    readonly int _port;
    readonly CryptoSession _crypto;
    TcpClient? _tcp;
    NetworkStream? _ns;
    Task? _recvTask;
    volatile bool _disposed;

    /// <summary>Peer's monitors (valid after a successful Handshake).</summary>
    public MonitorInfo[] Monitors { get; private set; } = Array.Empty<MonitorInfo>();
    public long FramesReceived;
    public bool IsConnected => !_disposed && _tcp is { Connected: true };

    public ScreenClient(string host, int port, string gridKey)
    {
        _host = host;
        _port = port;
        _crypto = new CryptoSession(CryptoSession.DeriveKey(gridKey));
    }

    /// <summary>Connect + authenticate; returns the peer's monitor list.
    /// Throws on network failure or key refusal.</summary>
    public MonitorInfo[] Handshake(uint myMachineId, int timeoutMs = 5000)
    {
        TcpClient tcp = new() { NoDelay = true };
        try
        {
            IAsyncResult ar = tcp.BeginConnect(_host, _port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                throw new TimeoutException($"no screen service on {_host}:{_port} (timed out)");
            tcp.EndConnect(ar);
            _tcp = tcp;
            NetworkStream ns = tcp.GetStream();
            _ns = ns;
            ns.ReadTimeout = timeoutMs;

            // Encrypted hello — proves the grid key before the peer reveals
            // anything about its layout.
            byte[] helloPt = new byte[5];
            helloPt[0] = 1; // protocol version
            BitConverter.TryWriteBytes(helloPt.AsSpan(1), myMachineId);
            SendEncrypted(ns, helloPt, AadHello);

            // Ack: encrypted monitor list.
            int len = BitConverter.ToInt32(ReadExact(ns, 4), 0);
            if (len <= 0 || len > 1024 * 1024)
                throw new InvalidOperationException("bad screen ack length");
            byte[]? ack = _crypto.Decrypt(ReadExact(ns, len), AadAck);
            if (ack == null)
                throw new InvalidOperationException("peer refused the connection — wrong grid key, or not an OpenBorders screen service");

            Monitors = ParseMonitors(Encoding.UTF8.GetString(ack));
            ns.ReadTimeout = Timeout.Infinite;
            return Monitors;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Ask the peer to stream the given monitor; frames arrive via
    /// the Frame event. Calling again switches monitors (the peer replaces
    /// its capture).</summary>
    public void StartView(int monitorIndex)
    {
        NetworkStream ns = _ns ?? throw new InvalidOperationException("not connected");
        byte[] cmd = new byte[5];
        cmd[0] = 1;
        BitConverter.TryWriteBytes(cmd.AsSpan(1), monitorIndex);
        SendEncrypted(ns, cmd, AadCmd);
        _recvTask ??= Task.Run(RecvLoop);
    }

    /// <summary>Tell the peer to stop capturing (the stream goes quiet).</summary>
    public void StopView()
    {
        try
        {
            if (_ns != null) SendEncrypted(_ns, new byte[] { 2 }, AadCmd);
        }
        catch { /* best effort */ }
    }

    // ---- input passthrough (phase 2: click-to-control) ----
    // Command kinds on the same encrypted cmd channel:
    //   3 = move (u16 xNorm, u16 yNorm — 0..65535 within the viewed monitor)
    //   4 = button (u8 button 0=left/1=right/2=middle, u8 down)
    //   5 = wheel (i16 delta, ±120 per notch)
    //   6 = key (i32 vk, u16 scan, u8 flags: bit0 up, bit1 extended)
    //   7 = release all buttons/modifiers (stuck-key safety)

    /// <summary>Cursor move, normalized 0..65535 within the viewed monitor.</summary>
    public void SendMouseMove(ushort xNorm, ushort yNorm)
    {
        byte[] c = new byte[5];
        c[0] = 3;
        BitConverter.TryWriteBytes(c.AsSpan(1), xNorm);
        BitConverter.TryWriteBytes(c.AsSpan(3), yNorm);
        SendCmd(c);
    }

    /// <summary>Button event: 0=left, 1=right, 2=middle.</summary>
    public void SendButton(byte button, bool down)
    {
        byte[] c = new byte[3];
        c[0] = 4;
        c[1] = button;
        c[2] = (byte)(down ? 1 : 0);
        SendCmd(c);
    }

    /// <summary>Wheel notch delta (±120 per notch).</summary>
    public void SendWheel(short delta)
    {
        byte[] c = new byte[3];
        c[0] = 5;
        BitConverter.TryWriteBytes(c.AsSpan(1), delta);
        SendCmd(c);
    }

    /// <summary>Key event. up = key-up; extended = KEYEVENTF_EXTENDEDKEY set.</summary>
    public void SendKey(int vk, ushort scan, bool up, bool extended)
    {
        byte[] c = new byte[8];
        c[0] = 6;
        BitConverter.TryWriteBytes(c.AsSpan(1), vk);
        BitConverter.TryWriteBytes(c.AsSpan(5), scan);
        c[7] = (byte)((up ? 1 : 0) | (extended ? 2 : 0));
        SendCmd(c);
    }

    /// <summary>Release all buttons/modifiers on the host. Sent when control
    /// is lost (alt-tab away, disconnect, monitor switch) so a vanished
    /// viewer can't leave the target machine holding a click or Ctrl.</summary>
    public void SendReleaseAll()
    {
        try { SendCmd(new byte[] { 7 }); } catch { /* best effort */ }
    }

    void SendCmd(byte[] cmd)
    {
        NetworkStream ns = _ns ?? throw new InvalidOperationException("not connected");
        SendEncrypted(ns, cmd, AadCmd);
    }

    void RecvLoop()
    {
        NetworkStream? ns = _ns;
        if (ns == null) return;
        string? reason = null;
        try
        {
            while (!_disposed)
            {
                int len = BitConverter.ToInt32(ReadExact(ns, 4), 0);
                if (len <= 0 || len > MaxFrameLen) { reason = "peer sent a malformed frame"; break; }
                byte[]? jpeg = _crypto.Decrypt(ReadExact(ns, len), AadFrame);
                if (jpeg == null) { reason = "frame failed authentication — key mismatch or tampering"; break; }
                FramesReceived++;
                Frame?.Invoke(jpeg);
            }
        }
        catch
        {
            if (!_disposed) reason = "peer stopped streaming";
        }
        if (reason != null && !_disposed) Closed?.Invoke(reason);
    }

    void SendEncrypted(NetworkStream ns, byte[] plaintext, byte[] aad)
    {
        byte[] blob = _crypto.Encrypt(plaintext, aad);
        WriteLen(ns, blob.Length);
        ns.Write(blob, 0, blob.Length);
    }

    static MonitorInfo[] ParseMonitors(string json)
    {
        List<MonitorInfo> list = new();
        using JsonDocument doc = JsonDocument.Parse(json);
        foreach (JsonElement e in doc.RootElement.EnumerateArray())
        {
            list.Add(new MonitorInfo(
                e.GetProperty("index").GetInt32(),
                e.GetProperty("width").GetInt32(),
                e.GetProperty("height").GetInt32(),
                e.GetProperty("primary").GetBoolean()));
        }
        return list.ToArray();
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
            if (r <= 0) throw new EndOfStreamException();
            off += r;
        }
        return buf;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _tcp?.Close(); } catch { }
        _tcp = null;
        _ns = null;
    }
}