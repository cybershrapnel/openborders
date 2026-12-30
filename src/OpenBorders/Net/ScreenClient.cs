using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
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
    /// <summary>A delta frame arrived: dirty rects + their JPEGs (receive
    /// thread). Apply on top of the last keyframe via FrameCombiner.</summary>
    public event Action<IReadOnlyList<(Rectangle Rect, byte[] Jpeg)>>? Delta;
    /// <summary>Fatal stream problem: peer closed, auth failure, tamper.</summary>
    public event Action<string>? Closed;

    static readonly byte[] AadHello = "ob-screen-hello"u8.ToArray();
    static readonly byte[] AadAck = "ob-screen-ack"u8.ToArray();
    static readonly byte[] AadCmd = "ob-screen-cmd"u8.ToArray();
    static readonly byte[] AadFrame = "ob-screen-frame"u8.ToArray();
    static readonly byte[] AadFile = "ob-screen-file"u8.ToArray();
    static readonly byte[] AadFileData = "ob-screen-filedata"u8.ToArray();
    static readonly byte[] AadPing = "ob-screen-ping"u8.ToArray();
    static readonly byte[] AadAudioHdr = "ob-audio-hdr"u8.ToArray();
    static readonly byte[] AadAudioData = "ob-audio-data"u8.ToArray();
    static readonly byte[] AadFileList = "ob-screen-filelist"u8.ToArray();
    const int MaxFrameLen = 8 * 1024 * 1024;
    const int FileChunkSize = 256 * 1024;
    const long MaxSendFileBytes = 100L * 1024 * 1024; // MWB-parity cap

    readonly string _host;
    readonly int _port;
    readonly CryptoSession _crypto;
    readonly object _sendLock = new();
    readonly ConcurrentDictionary<uint, TaskCompletionSource<bool>> _pendingFileAcks = new();
    readonly ConcurrentDictionary<uint, TaskCompletionSource<(bool Ok, string Detail)>> _pendingFetches = new();
    readonly object _fetchLock = new();       // serializes fetch requests: one file on the wire
    IncomingFetch? _incoming;                 // file currently being reassembled FROM the peer
    TaskCompletionSource<string>? _fileListTcs;
    uint _fetchSeq;
    TcpClient? _tcp;
    NetworkStream? _ns;
    Task? _recvTask;
    volatile bool _disposed;

    /// <summary>Peer's monitors (valid after a successful Handshake).</summary>
    public MonitorInfo[] Monitors { get; private set; } = Array.Empty<MonitorInfo>();
    public long FramesReceived;
    /// <summary>JPEG bytes received — feeds the viewer's KB/s readout.</summary>
    public long BytesReceived;
    /// <summary>Audio PCM bytes received (ob-audio-data chunks).</summary>
    public long AudioBytesReceived;
    /// <summary>Fires once when a session's audio starts: [u32 rate][u16 ch][u16 bits].</summary>
    public event Action<byte[]>? AudioFormat;
    /// <summary>Fires per audio chunk: normalized 16-bit stereo PCM.</summary>
    public event Action<byte[]>? AudioData;
    /// <summary>Last round-trip time in ms from a ping echo; -1 until one lands.
    /// (Not volatile — C# forbids it on double; x64 64-bit reads/writes are
    /// atomic in practice and this only feeds a status readout.)</summary>
    public double LastRttMs = -1;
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
            _recvTask ??= Task.Run(RecvLoop); // frames + file acks flow from here on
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

    // ---- file-drop relay (drag a file onto the viewer => ship it to the peer) ----

    /// <summary>Send a local file to the peer over the sideband. Blocks until
    /// the peer confirms (wrote it to disk after a SHA-256 check) or the
    /// timeout hits. Call from a background thread. fileIndex correlates the
    /// ack; each file is Begin/chunks/End on the same encrypted channel.</summary>
    public (bool Ok, string Detail) SendFile(string path, uint fileIndex = 0, int timeoutMs = 120_000)
    {
        NetworkStream ns = _ns ?? throw new InvalidOperationException("not connected");
        FileInfo fi = new(path);
        if (!fi.Exists) return (false, "file not found");
        if (fi.Length <= 0) return (false, "file is empty");
        if (fi.Length > MaxSendFileBytes)
            return (false, $"file too large ({fi.Length / (1024.0 * 1024):0} KB; cap is {MaxSendFileBytes / (1024 * 1024)} MB)");
        string name = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(name)) return (false, "bad file name");

        byte[] hash;
        using (FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            hash = SHA256.HashData(fs); // pass 1: integrity digest (streamed, no full in-memory copy)

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingFileAcks[fileIndex] = tcs; // register BEFORE Begin: no ack race
        try
        {
            // Begin: [1][u32 fileIndex][u32 nameLen][name utf8][u64 size][sha256]
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            byte[] begin = new byte[49 + nameBytes.Length];
            begin[0] = 1;
            BitConverter.TryWriteBytes(begin.AsSpan(1), fileIndex);
            BitConverter.TryWriteBytes(begin.AsSpan(5), (uint)nameBytes.Length);
            nameBytes.CopyTo(begin, 9);
            BitConverter.TryWriteBytes(begin.AsSpan(9 + nameBytes.Length), fi.Length);
            hash.CopyTo(begin, 17 + nameBytes.Length);
            SendEncrypted(ns, begin, AadFile);

            // Chunks: [u32 chunkLen][bytes]
            using (FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                byte[] buf = new byte[FileChunkSize];
                int read;
                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    byte[] chunk = new byte[4 + read];
                    BitConverter.TryWriteBytes(chunk, (uint)read);
                    Buffer.BlockCopy(buf, 0, chunk, 4, read);
                    SendEncrypted(ns, chunk, AadFileData);
                }
            }

            // End: [2][u32 fileIndex]
            byte[] end = new byte[5];
            end[0] = 2;
            BitConverter.TryWriteBytes(end.AsSpan(1), fileIndex);
            SendEncrypted(ns, end, AadFile);

            if (!tcs.Task.Wait(timeoutMs)) return (false, "peer did not confirm in time");
            return tcs.Task.Result
                ? (true, "delivered")
                : (false, "peer refused the file (name/size limits, or integrity check failed)");
        }
        catch (Exception ex)
        {
            return (false, "send failed: " + ex.Message);
        }
        finally
        {
            _pendingFileAcks.TryRemove(fileIndex, out _);
        }
    }

    void SendCmd(byte[] cmd)
    {
        NetworkStream ns = _ns ?? throw new InvalidOperationException("not connected");
        SendEncrypted(ns, cmd, AadCmd);
    }

    /// <summary>Latency probe: the peer echoes the timestamp verbatim under
    /// "ob-screen-ping"; LastRttMs then carries the measured round trip.</summary>
    public void SendPing()
    {
        NetworkStream ns = _ns ?? throw new InvalidOperationException("not connected");
        byte[] payload = new byte[8];
        BitConverter.TryWriteBytes(payload, Environment.TickCount64);
        SendEncrypted(ns, payload, AadPing);
    }

    /// <summary>Turn the peer's output audio ON (cmd kind 8): the host starts
    /// WASAPI loopback capture and streams normalized PCM until kind 9 or disconnect.</summary>
    public void SendAudioStart() => SendCmd(new byte[] { 8 });

    /// <summary>Turn the peer's output audio OFF (cmd kind 9).</summary>
    public void SendAudioStop() => SendCmd(new byte[] { 9 });

    /// <summary>Ask the host to raise Ctrl+Alt+Del (SAS). The host needs the
    /// OpenBorders.Sas helper service installed (Setup → Secure desktop).</summary>
    public void SendCad() => SendCmd(new byte[] { 12 });

    // ---- remote file browser (pull files FROM the peer) ----

    /// <summary>Ask the peer for its share-root listing (JSON: [{n,s,t}]).
    /// Blocks up to timeoutMs. Call from a background thread.</summary>
    public string RequestFileList(int timeoutMs = 5000)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fileListTcs = tcs;
        try
        {
            SendCmd(new byte[] { 10 });
            if (!tcs.Task.Wait(timeoutMs)) throw new TimeoutException("peer did not answer the file list in time");
            return tcs.Task.Result;
        }
        finally { _fileListTcs = null; }
    }

    /// <summary>Fetch one file from the peer's share root into destDir. Blocks
    /// until the peer delivers, we verify (SHA-256) and write, or the timeout
    /// hits. Fetches are serialized: one file on the wire at a time.</summary>
    public (bool Ok, string Detail) FetchFile(string name, string destDir, int timeoutMs = 120_000)
    {
        lock (_fetchLock)
        {
            uint idx = (uint)Interlocked.Increment(ref _fetchSeq);
            var tcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingFetches[idx] = tcs;
            _incoming = new IncomingFetch { DestDir = destDir };
            try
            {
                byte[] nameBytes = Encoding.UTF8.GetBytes(name);
                if (nameBytes.Length > 1024) return (false, "file name too long");
                byte[] cmd = new byte[5 + nameBytes.Length];
                cmd[0] = 11;
                BitConverter.TryWriteBytes(cmd.AsSpan(1), (uint)nameBytes.Length);
                nameBytes.CopyTo(cmd, 5);
                SendCmd(cmd);
                if (!tcs.Task.Wait(timeoutMs)) return (false, "peer did not deliver in time");
                return tcs.Task.Result;
            }
            catch (Exception ex) { return (false, "fetch failed: " + ex.Message); }
            finally
            {
                _pendingFetches.TryRemove(idx, out _);
                IncomingFetch? inc = _incoming;
                _incoming = null;
                try { inc?.Buf.Dispose(); } catch { }
            }
        }
    }

    /// <summary>State for one file being fetched FROM the peer (the S→C mirror
    /// of the drop relay). At most one is in flight per connection — fetches
    /// are serialized client- and server-side.</summary>
    sealed class IncomingFetch
    {
        public string Name = "";
        public string DestDir = "";
        public long Size = -1;
        public byte[]? Sha;
        public readonly MemoryStream Buf = new();
        public bool Aborted;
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
                if (len <= 0 || len > MaxFrameLen) { reason = "peer sent a malformed message"; break; }
                byte[] blob = ReadExact(ns, len);

                byte[]? frame = _crypto.Decrypt(blob, AadFrame);
                if (frame != null && frame.Length >= 1)
                {
                    FramesReceived++;
                    BytesReceived += frame.Length;
                    if (frame[0] == 0) // keyframe: [jpeg]
                    {
                        if (frame.Length > 1) Frame?.Invoke(frame[1..]);
                    }
                    else if (frame[0] == 1 && frame.Length >= 3) // delta: [u16 n]{rect+jpeg}
                    {
                        int n = frame[1] | (frame[2] << 8);
                        if (n > 0 && n <= 64 && frame.Length >= 3 + n * 12)
                        {
                            var list = new List<(Rectangle, byte[])>(n);
                            int off = 3;
                            bool ok = true;
                            for (int i = 0; i < n && ok; i++)
                            {
                                short x = (short)(frame[off] | (frame[off + 1] << 8));
                                short y = (short)(frame[off + 2] | (frame[off + 3] << 8));
                                int w = frame[off + 4] | (frame[off + 5] << 8);
                                int h = frame[off + 6] | (frame[off + 7] << 8);
                                int jl = BitConverter.ToInt32(frame, off + 8);
                                if (jl <= 0 || off + 12 + jl > frame.Length) { ok = false; break; }
                                list.Add((new Rectangle(x, y, w, h), frame.AsSpan(off + 12, jl).ToArray()));
                                off += 12 + jl;
                            }
                            if (ok && list.Count > 0) Delta?.Invoke(list);
                        }
                    }
                    continue;
                }

                byte[]? ping = _crypto.Decrypt(blob, AadPing);
                if (ping != null && ping.Length >= 8)
                {
                    long t0 = BitConverter.ToInt64(ping, 0);
                    double rtt = Environment.TickCount64 - t0;
                    LastRttMs = rtt >= 0 ? Math.Min(rtt, 60000) : 0;
                    continue;
                }

                byte[]? ahdr = _crypto.Decrypt(blob, AadAudioHdr);
                if (ahdr != null) { AudioFormat?.Invoke(ahdr); continue; }

                byte[]? adata = _crypto.Decrypt(blob, AadAudioData);
                if (adata != null && adata.Length >= 4)
                {
                    int pcmLen = BitConverter.ToInt32(adata, 0);
                    if (pcmLen > 0 && pcmLen <= adata.Length - 4)
                    {
                        AudioBytesReceived += pcmLen;
                        byte[] pcm = new byte[pcmLen];
                        Buffer.BlockCopy(adata, 4, pcm, 0, pcmLen);
                        AudioData?.Invoke(pcm);
                    }
                    continue;
                }

                byte[]? flist = _crypto.Decrypt(blob, AadFileList);
                if (flist != null) { _fileListTcs?.TrySetResult(Encoding.UTF8.GetString(flist)); continue; }

                byte[]? fdata = _crypto.Decrypt(blob, AadFileData); // incoming fetched-file chunks
                if (fdata != null && fdata.Length >= 4)
                {
                    int clen = BitConverter.ToInt32(fdata, 0);
                    IncomingFetch? inc = _incoming;
                    if (inc != null && clen > 0 && clen <= fdata.Length - 4)
                    {
                        if (inc.Buf.Length + clen > MaxSendFileBytes + 4096) inc.Aborted = true; // runaway guard
                        else inc.Buf.Write(fdata, 4, clen);
                    }
                    continue;
                }

                byte[]? fmsg = _crypto.Decrypt(blob, AadFile);
                if (fmsg != null && fmsg.Length >= 1)
                {
                    byte fk = fmsg[0];
                    if (fk == 3 && fmsg.Length >= 6) // [3][u32 idx][u8 ok]: ack for a file WE sent, or a fetch refusal
                    {
                        uint idx = BitConverter.ToUInt32(fmsg, 1);
                        bool ok = fmsg[5] != 0;
                        if (_pendingFileAcks.TryGetValue(idx, out TaskCompletionSource<bool>? tcs))
                            tcs.TrySetResult(ok);
                        else if (_pendingFetches.TryGetValue(idx, out TaskCompletionSource<(bool, string)>? ft))
                            ft.TrySetResult(ok ? (true, "") : (false, "peer refused the file (missing, too large, or unsafe name)"));
                        continue;
                    }
                    if (fk == 1 && fmsg.Length >= 49) // fetch Begin: [1][idx][nameLen][name][size][sha256]
                    {
                        int nameLen = BitConverter.ToInt32(fmsg, 5);
                        if (nameLen > 0 && nameLen <= 1024 && fmsg.Length >= 49 + nameLen)
                        {
                            var inc = _incoming ?? new IncomingFetch();
                            inc.Name = Encoding.UTF8.GetString(fmsg, 9, nameLen);
                            inc.Size = BitConverter.ToInt64(fmsg, 9 + nameLen);
                            inc.Sha = fmsg.AsSpan(17 + nameLen, 32).ToArray();
                            _incoming = inc;
                        }
                        continue;
                    }
                    if (fk == 2 && fmsg.Length >= 5) // fetch End: verify + write + ack
                    {
                        CompleteIncomingFetch(BitConverter.ToUInt32(fmsg, 1));
                        continue;
                    }
                }

                reason = "message failed authentication — key mismatch or tampering";
                break;
            }
        }
        catch
        {
            if (!_disposed) reason = "peer stopped streaming";
        }
        if (reason != null && !_disposed) Closed?.Invoke(reason);
    }

    /// <summary>Peer finished sending a fetched file: verify size + SHA-256,
    /// write it locally (sanitized, collision-suffixed), ack, and complete the
    /// waiter. Runs on the recv thread.</summary>
    void CompleteIncomingFetch(uint idx)
    {
        IncomingFetch? inc = _incoming;
        _incoming = null;
        bool ok = false;
        string detail = "";
        try
        {
            if (inc == null) detail = "no fetch in flight";
            else if (inc.Aborted) detail = "exceeded the size cap";
            else if (inc.Sha == null || inc.Buf.Length != inc.Size) detail = $"size mismatch ({inc.Buf.Length} != {inc.Size})";
            else if (!SHA256.HashData(inc.Buf.ToArray()).AsSpan().SequenceEqual(inc.Sha)) detail = "SHA-256 mismatch";
            else
            {
                string safe = ScreenServer.SanitizeDropName(inc.Name);
                if (safe.Length == 0) detail = "unsafe file name";
                else
                {
                    string dir = string.IsNullOrWhiteSpace(inc.DestDir)
                        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "OpenBorders")
                        : inc.DestDir;
                    string dest = UniqueIncomingPath(dir, safe);
                    Directory.CreateDirectory(dir);
                    File.WriteAllBytes(dest, inc.Buf.ToArray());
                    ok = true;
                    detail = Path.GetFileName(dest);
                }
            }
        }
        catch (Exception ex) { detail = "write failed: " + ex.Message; }
        finally { try { inc?.Buf.Dispose(); } catch { } }
        try
        {
            byte[] ack = new byte[6];
            ack[0] = 3;
            BitConverter.TryWriteBytes(ack.AsSpan(1), idx);
            ack[5] = (byte)(ok ? 1 : 0);
            NetworkStream? ns = _ns;
            if (ns != null) SendEncrypted(ns, ack, AadFile);
        }
        catch { /* best effort */ }
        if (_pendingFetches.TryGetValue(idx, out TaskCompletionSource<(bool, string)>? t))
            t.TrySetResult((ok, detail));
    }

    /// <summary>Local write path for fetched files: " (1)" collision suffixing,
    /// same rule as the drop relay's writer.</summary>
    static string UniqueIncomingPath(string dir, string safe)
    {
        string path = Path.Combine(dir, safe);
        int n = 1;
        while (File.Exists(path))
        {
            string stem = Path.GetFileNameWithoutExtension(safe);
            string ext = Path.GetExtension(safe);
            path = Path.Combine(dir, $"{stem} ({n}){ext}");
            n++;
        }
        return path;
    }

    void SendEncrypted(NetworkStream ns, byte[] plaintext, byte[] aad)
    {
        byte[] blob = _crypto.Encrypt(plaintext, aad);
        lock (_sendLock) // each message atomic: input + file chunks share this socket
        {
            WriteLen(ns, blob.Length);
            ns.Write(blob, 0, blob.Length);
        }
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