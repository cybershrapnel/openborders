using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;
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
///   S→C frame: len | Enc([0]=keyframe [jpeg] | [1]=delta
///        [u16 n]{[i16 x][i16 y][u16 w][u16 h][u32 len][jpeg]}, aad "ob-screen-frame")
///   C↔S ping:  len | Enc([u64 tickCount64],          aad "ob-screen-ping")
///              (viewer probes RTT at 1 Hz; the peer echoes the bytes verbatim)
///   C→S audio: cmd 8 = start output-audio stream | 9 = stop
///   S→C audio: len | Enc([u32 rate][u16 ch=2][u16 bits=16], aad "ob-audio-hdr")
///              then len | Enc([u32 pcmLen][pcm16 stereo],   aad "ob-audio-data")
///
/// The encrypted hello is the auth gate: a peer without the grid key gets
/// nothing — not even the monitor list. v1 scope: one capture task per
/// shared per-monitor capture with tile-hash dedupe (skip unchanged frames,
/// delta rects for partial change, keyframe for joins/full change), GDI
/// CopyFromScreen at ~20 fps, JPEG quality 65, view-only (no input passthrough).
/// </summary>
public sealed class ScreenServer : IDisposable
{
    /// <summary>Sideband port rule: grid port + 102 (15200 → 15302).</summary>
    public static int PortFor(int gridPort) => gridPort + 102;

    const byte ProtocolVer = 1;
    internal const long JpegQuality = 65;
    internal const int TargetFps = 20;
    const int MaxCmdLen = 4096;
    const int MaxMsgLen = 8 * 1024 * 1024;            // general C→S message cap (covers file chunks)
    const int MaxFileChunkLen = 1024 * 1024;          // single file-drop chunk cap
    const long MaxFileDropBytes = 100L * 1024 * 1024; // per-file cap (MWB parity: 100 MB)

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
    const int FetchChunkSize = 256 * 1024; // fetched-file chunks mirror the drop relay

    internal static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    readonly AppConfig _cfg;
    readonly CryptoSession _crypto;
    TcpListener? _listener;
    CancellationTokenSource? _cts;
    readonly List<TcpClient> _clients = new();
    readonly Dictionary<int, MonitorCapture> _captures = new(); // monitorIndex → shared capture (perf pass)
    readonly object _capturesLock = new();
    readonly FrameExportReader _exportReader = new(); // M5: MttVDD frame-export virtual monitors
    int _connSeq; // per-connection viewer id
    readonly object _clientsLock = new();

    /// <summary>Optional log sink (Session wires this into the app log).</summary>
    public event Action<string>? StatusMessage;

    /// <summary>Fires for every injected input event (diagnostics + self-test).</summary>
    public event Action<string>? InputInjected;

    /// <summary>Fires when a viewer asks this machine to raise Ctrl+Alt+Del
    /// (the optional OpenBorders.Sas helper service does the actual SendSAS —
    /// it is the only context Windows honors it from).</summary>
    public event Action? CadRequested;

    /// <summary>Fires when the secure (Winlogon) desktop takes / releases
    /// input on THIS machine (Ctrl+Alt+Del, UAC, logon screen).</summary>
    public event Action<bool>? SecureDesktopChanged;

    volatile bool _secureDesktop;

    /// <summary>True while the secure (Winlogon) desktop owns input here.</summary>
    public bool OnSecureDesktop => _secureDesktop;

    /// <summary>Where dropped files land. Null =&gt; %USERPROFILE%\Downloads\OpenBorders.
    /// Self-test overrides this to a temp dir so it never touches the real
    /// Downloads folder.</summary>
    public string? FileDropDirectory { get; set; }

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
        _ = Task.Run(() => SecureDesktopLoop(_cts.Token));
        StatusMessage?.Invoke($"screen server listening on port {PortFor(_cfg.Port)}");
    }

    /// <summary>Poll the input desktop 1×/s: the secure (Winlogon) desktop
    /// means capture/injection are paused machine-wide until it releases.</summary>
    void SecureDesktopLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool secure;
            try { secure = Native.IsOnSecureDesktop(); }
            catch { secure = false; }
            if (secure != _secureDesktop)
            {
                _secureDesktop = secure;
                StatusMessage?.Invoke(secure
                    ? "⚠ secure desktop ACTIVE — Ctrl+Alt+Del / UAC / logon; capture and injection paused"
                    : "secure desktop released — normal desktop restored");
                SecureDesktopChanged?.Invoke(secure);
            }
            try { ct.WaitHandle.WaitOne(1000); }
            catch { return; }
        }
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
        int connId = Interlocked.Increment(ref _connSeq);
        int watching = -1; // monitorIndex this viewer is attached to (-1 = none)
        CancellationTokenSource? audioCts = null;
        object fetchSendLock = new();                  // one fetched file on the wire at a time
        TaskCompletionSource<bool>? fetchAckTcs = null; // viewer ack for the in-flight fetch
        uint fetchSeq = 0;                              // per-connection fetch correlation index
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
            List<MonitorRect> mons = EffectiveMonitors(out int physCount);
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

            // ---- unified message loop: commands, input, file drops. Each
            // C→S message is [u32 len][blob]; the blob is authenticated under
            // exactly one AAD, so we try each known AAD in turn (cmd is by far
            // the most common, so it is checked first).
            ns.ReadTimeout = Timeout.Infinite;
            FileDrop drop = new();
            while (_cts != null && !_cts.IsCancellationRequested)
            {
                int len = BitConverter.ToInt32(ReadExact(ns, 4), 0);
                if (len <= 0 || len > MaxMsgLen) break;
                byte[] blob = ReadExact(ns, len);

                byte[]? cmd = _crypto.Decrypt(blob, AadCmd);
                if (cmd == null || cmd.Length < 1)
                {
                    // Not a command — ping echo (latency probe), then file-drop.
                    byte[]? ping = _crypto.Decrypt(blob, AadPing);
                    if (ping != null) { SendPingEcho(ns, ping, sendLock); continue; }
                    byte[]? fdata = _crypto.Decrypt(blob, AadFileData);
                    if (fdata != null) { HandleFileDropChunk(drop, fdata); continue; }
                    byte[]? fmeta = _crypto.Decrypt(blob, AadFile);
                    if (fmeta != null)
                    {
                        if (fmeta.Length >= 6 && fmeta[0] == 3) { fetchAckTcs?.TrySetResult(fmeta[5] != 0); continue; } // viewer acked a fetched file
                        HandleFileDropMeta(drop, fmeta, ns, sendLock);
                        continue;
                    }
                    break; // not decryptable under any known AAD: tamper / desync
                }
                if (cmd.Length > MaxCmdLen) break;
                byte kind = cmd[0];
                if (kind == 0) break; // quit
                if (kind == 2) { if (watching >= 0) { Unwatch(connId); watching = -1; } continue; } // stop viewing
                if (kind == 8) // start audio: stream this machine's output to the viewer
                {
                    audioCts?.Cancel();
                    audioCts = new CancellationTokenSource();
                    CancellationToken act = audioCts.Token;
                    _ = Task.Run(() => AudioLoop(ns, sendLock, act));
                    continue;
                }
                if (kind == 9) { audioCts?.Cancel(); audioCts = null; continue; } // stop audio
                if (kind == 12) { CadRequested?.Invoke(); continue; } // viewer asked for Ctrl+Alt+Del
                if (kind == 10) { SendFileList(ns, sendLock); continue; } // file browser: list the share root
                if (kind == 11 && cmd.Length >= 5) // file fetch: [11][u32 nameLen][name]
                {
                    int nameLen = BitConverter.ToInt32(cmd, 1);
                    if (nameLen > 0 && nameLen <= cmd.Length - 5)
                    {
                        string rawName = System.Text.Encoding.UTF8.GetString(cmd, 5, nameLen);
                        uint idx = ++fetchSeq;
                        _ = Task.Run(() =>
                        {
                            void Refuse(string why)
                            {
                                StatusMessage?.Invoke("file fetch refused: " + why);
                                try { SendFileAck(ns, sendLock, idx, false); } catch { /* peer gone */ }
                            }
                            try
                            {
                                // Resolve under the share root (the drop folder) —
                                // sanitized name + containment check: a fetch can
                                // never escape the root, and missing files refuse.
                                string root = EffectiveDropDir;
                                string safe = SanitizeDropName(rawName);
                                string rootFull = Path.GetFullPath(root);
                                string full = Path.GetFullPath(Path.Combine(root, safe));
                                if (safe.Length == 0 ||
                                    !full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                { Refuse($"unsafe name '{rawName}'"); return; }
                                if (!File.Exists(full)) { Refuse($"'{rawName}' not found"); return; }
                                FileInfo fi = new(full);
                                if (fi.Length > MaxFileDropBytes) { Refuse($"'{safe}' too large"); return; }

                                lock (fetchSendLock) // one file on the wire at a time per connection
                                {
                                    try
                                    {
                                        byte[] hash;
                                        using (FileStream fs = new(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                            hash = SHA256.HashData(fs);
                                        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                                        fetchAckTcs = tcs;
                                        try
                                        {
                                            // Begin mirrors the drop relay: [1][idx][nameLen][name][size][sha256]
                                            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(safe);
                                            byte[] begin = new byte[49 + nameBytes.Length];
                                            begin[0] = 1;
                                            BitConverter.TryWriteBytes(begin.AsSpan(1), idx);
                                            BitConverter.TryWriteBytes(begin.AsSpan(5), (uint)nameBytes.Length);
                                            nameBytes.CopyTo(begin, 9);
                                            BitConverter.TryWriteBytes(begin.AsSpan(9 + nameBytes.Length), fi.Length);
                                            hash.CopyTo(begin, 17 + nameBytes.Length);
                                            lock (sendLock) { byte[] bb = _crypto.Encrypt(begin, AadFile); WriteLen(ns, bb.Length); ns.Write(bb, 0, bb.Length); }

                                            using (FileStream fs = new(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                            {
                                                byte[] buf = new byte[FetchChunkSize];
                                                int read;
                                                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                                                {
                                                    byte[] chunk = new byte[4 + read];
                                                    BitConverter.TryWriteBytes(chunk, (uint)read);
                                                    Buffer.BlockCopy(buf, 0, chunk, 4, read);
                                                    lock (sendLock) { byte[] cb = _crypto.Encrypt(chunk, AadFileData); WriteLen(ns, cb.Length); ns.Write(cb, 0, cb.Length); }
                                                }
                                            }

                                            byte[] end = new byte[5];
                                            end[0] = 2;
                                            BitConverter.TryWriteBytes(end.AsSpan(1), idx);
                                            lock (sendLock) { byte[] eb = _crypto.Encrypt(end, AadFile); WriteLen(ns, eb.Length); ns.Write(eb, 0, eb.Length); }
                                            StatusMessage?.Invoke($"file fetch: sending '{safe}' ({fi.Length} bytes)");
                                            if (!tcs.Task.Wait(60_000)) StatusMessage?.Invoke($"file fetch '{safe}': viewer never acked");
                                            else StatusMessage?.Invoke(tcs.Task.Result ? $"file fetch '{safe}': viewer saved it" : $"file fetch '{safe}': viewer rejected it");
                                        }
                                        finally { fetchAckTcs = null; }
                                    }
                                    catch (Exception ex) { Refuse("send failed: " + ex.Message); }
                                }
                            }
                            catch (Exception ex) { Refuse(ex.Message); }
                        });
                    }
                    continue;
                }
                if (kind == 1 && cmd.Length >= 5)
                {
                    int mi = BitConverter.ToInt32(cmd, 1);
                    viewMonitor = mi;
                    if (watching != mi) // shared capture registry: attach this viewer to mi
                    {
                        if (watching >= 0) Unwatch(connId);
                        Watch(connId, mi, ns, sendLock);
                        watching = mi;
                    }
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
                    if (viewMonitor >= physCount) continue; // virtual monitor: view-only in v1 (input would hit the real desktop)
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
            if (watching >= 0) Unwatch(connId);
            audioCts?.Cancel();
            // Stuck-key safety (same rule as mesh handoff): if this peer sent
            // input, release buttons/modifiers so a vanished viewer can't
            // leave the host holding a click or Ctrl.
            if (gotInput) { try { Injector.ReleaseAll(); } catch { } }
            try { tcp.Close(); } catch { }
            lock (_clientsLock) _clients.Remove(tcp);
        }
    }

    // ---- shared screen capture (perf pass): one capture loop per monitor,
    // every viewer of that monitor rides the same encoded frames. ----

    /// <summary>Physical monitors plus — when enabled and frames are being
    /// exported — the MttVDD virtual monitors (M5), which always sort last.
    /// physicalCount tells callers where the virtual range starts (input
    /// gating, capture routing).</summary>
    List<MonitorRect> EffectiveMonitors(out int physicalCount)
    {
        List<MonitorRect> phys = MonitorTopology.GetLocalMonitors();
        physicalCount = phys.Count;
        if (!_cfg.VirtualMonitorsEnabled) return phys;
        try
        {
            _exportReader.EnsureStarted();
            List<(int Index, int Width, int Height, long Frames)> virts = _exportReader.DetectedMonitors();
            if (virts.Count == 0) return phys;
            List<MonitorRect> all = new(phys);
            foreach (var v in virts)
                all.Add(new MonitorRect(0, 0, v.Width, v.Height, false));
            return all;
        }
        catch
        {
            return phys; // reader failures must never break the screen path
        }
    }

    void Watch(int connId, int monitorIndex, NetworkStream ns, object sendLock)
    {
        lock (_capturesLock)
        {
            if (!_captures.TryGetValue(monitorIndex, out MonitorCapture? cap))
            {
                List<MonitorRect> phys = MonitorTopology.GetLocalMonitors();
                if (monitorIndex < 0) return;
                if (monitorIndex < phys.Count)
                {
                    cap = new MonitorCapture(monitorIndex, phys[monitorIndex]);
                }
                else
                {
                    // Virtual monitor (M5 frame export): indices >= physical count.
                    if (!_cfg.VirtualMonitorsEnabled) return;
                    _exportReader.EnsureStarted();
                    List<(int Index, int Width, int Height, long Frames)> virts = _exportReader.DetectedMonitors();
                    int pos = monitorIndex - phys.Count;
                    if (pos < 0 || pos >= virts.Count) return;
                    int exportIndex = virts[pos].Index;
                    Func<Bitmap> grab = () => _exportReader.GrabLatest(exportIndex)
                        ?? new Bitmap(16, 16, PixelFormat.Format24bppRgb); // defensive; MonitorCapture disposes
                    cap = new MonitorCapture(monitorIndex, new MonitorRect(0, 0, virts[pos].Width, virts[pos].Height, false), grab);
                }
                _captures[monitorIndex] = cap;
            }
            MonitorCapture c = cap;
            c.AddViewer(connId, payload =>
            {
                try { SendFrame(ns, sendLock, payload); }
                catch { c.RemoveViewer(connId); } // stream died — drop this viewer
            });
        }
    }

    void Unwatch(int connId)
    {
        lock (_capturesLock)
            foreach (MonitorCapture cap in _captures.Values) cap.RemoveViewer(connId);
    }

    void SendFrame(NetworkStream ns, object sendLock, byte[] payload)
    {
        byte[] blob = _crypto.Encrypt(payload, AadFrame);
        lock (sendLock)
        {
            WriteLen(ns, blob.Length);
            ns.Write(blob, 0, blob.Length);
        }
    }

    /// <summary>Grid audio ("the cable is the network"): stream this machine's
    /// default output (WASAPI loopback) to one viewer, normalized to 16-bit
    /// stereo PCM at the mix rate. Format header first (ob-audio-hdr), then
    /// ~30 ms chunks (ob-audio-data). Silence flows too — the cable is always
    /// hot, VB-Cable style; a silent-buffer skip can come later.</summary>
    void AudioLoop(NetworkStream ns, object sendLock, CancellationToken ct)
    {
        WasapiLoopbackCapture cap;
        try { cap = new WasapiLoopbackCapture(); }
        catch (Exception ex)
        {
            StatusMessage?.Invoke("audio: no loopback endpoint — " + ex.Message);
            return;
        }
        WaveFormat mix = cap.WaveFormat;
        bool hdrSent = false;
        bool loggedErr = false;
        cap.DataAvailable += (_, e) =>
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                if (!hdrSent)
                {
                    hdrSent = true;
                    byte[] hdr = new byte[8];
                    BitConverter.TryWriteBytes(hdr, mix.SampleRate);
                    BitConverter.TryWriteBytes(hdr.AsSpan(4), (ushort)2);  // always stereo
                    BitConverter.TryWriteBytes(hdr.AsSpan(6), (ushort)16); // always 16-bit
                    byte[] hblob = _crypto.Encrypt(hdr, AadAudioHdr);
                    lock (sendLock) { WriteLen(ns, hblob.Length); ns.Write(hblob, 0, hblob.Length); }
                    Session.Log($"audio: first capture buffer ({e.BytesRecorded} bytes)");
                }
                byte[] pcm = ToPcm16Stereo(e.Buffer, e.BytesRecorded, mix);
                if (pcm.Length == 0) return;
                byte[] payload = new byte[4 + pcm.Length];
                BitConverter.TryWriteBytes(payload, pcm.Length);
                Buffer.BlockCopy(pcm, 0, payload, 4, pcm.Length);
                byte[] blob = _crypto.Encrypt(payload, AadAudioData);
                lock (sendLock) { WriteLen(ns, blob.Length); ns.Write(blob, 0, blob.Length); }
            }
            catch (Exception ex)
            {
                if (!loggedErr) { loggedErr = true; Session.Log("audio: chunk error: " + ex.Message); }
            }
        };
        try { cap.StartRecording(); }
        catch (Exception ex)
        {
            StatusMessage?.Invoke("audio: capture start failed — " + ex.Message);
            try { cap.Dispose(); } catch { }
            return;
        }
        Session.Log($"audio: capture started ({mix.SampleRate} Hz, {mix.Channels} ch, {mix.BitsPerSample}-bit {mix.Encoding})");
        StatusMessage?.Invoke($"audio: streaming output ({mix.SampleRate} Hz mix -> 16-bit stereo)");
        try { ct.WaitHandle.WaitOne(); } catch { }
        try { cap.StopRecording(); } catch { }
        try { cap.Dispose(); } catch { }
    }

    /// <summary>Normalize any WASAPI mix format (float32/int32/int24/int16,
    /// 1-8 channels) to 16-bit stereo PCM: first two channels become L/R,
    /// mono is duplicated. Listening-grade quality, and the wire format stays
    /// trivial for every client.</summary>
    static byte[] ToPcm16Stereo(byte[] buf, int len, WaveFormat mix)
    {
        int ch = Math.Max(1, mix.Channels);
        int bps = Math.Max(1, mix.BitsPerSample / 8);
        int frames = len / (ch * bps);
        if (frames <= 0) return Array.Empty<byte>();
        bool isFloat = mix.Encoding == WaveFormatEncoding.IeeeFloat;
        byte[] outBuf = new byte[frames * 4];
        for (int f = 0; f < frames; f++)
        {
            double l = 0, r = 0;
            int srcOff = f * ch * bps;
            for (int c = 0; c < ch; c++)
            {
                double v = ReadSample(buf, srcOff + c * bps, isFloat, mix.BitsPerSample);
                if (c == 0) l = v;
                else if (c == 1) r = v;
            }
            if (ch == 1) r = l;
            WriteSample16(outBuf, f * 4, l);
            WriteSample16(outBuf, f * 4 + 2, r);
        }
        return outBuf;
    }

    /// <summary>One source sample as a double in [-1, 1] (decimal constants
    /// only — this file must survive the secret-scrubber untouched).</summary>
    static double ReadSample(byte[] buf, int off, bool isFloat, int bits)
    {
        if (isFloat)
        {
            if (bits == 32 && off + 4 <= buf.Length) return BitConverter.ToSingle(buf, off);
            if (bits == 64 && off + 8 <= buf.Length) return BitConverter.ToDouble(buf, off);
            return 0;
        }
        if (bits == 16 && off + 2 <= buf.Length) return BitConverter.ToInt16(buf, off) / 32768.0;
        if (bits == 32 && off + 4 <= buf.Length) return BitConverter.ToInt32(buf, off) / 2147483648.0;
        if (bits == 24 && off + 3 <= buf.Length)
        {
            int v = buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16);
            if (v >= 8388608) v -= 16777216; // two's-complement sign extension, 24-bit
            return v / 8388608.0;
        }
        return 0;
    }

    static void WriteSample16(byte[] buf, int off, double v)
    {
        double x = Math.Clamp(v, -1.0, 1.0);
        short s = (short)Math.Round(x * (x < 0 ? 32768.0 : 32767.0));
        buf[off] = (byte)(s & 255);
        buf[off + 1] = (byte)((s >> 8) & 255);
    }

    internal static EncoderParameters JpegParams()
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

    // ---- file-drop relay (a peer drops files onto the viewer; we receive,
    //      verify and write them). Wire, all under the sideband's AES-GCM:
    //      Begin  C→S  Enc([1][u32 fileIndex][u32 nameLen][name][u64 size][sha256], "ob-screen-file")
    //      Chunk  C→S  Enc([u32 chunkLen][bytes],                        "ob-screen-filedata")
    //      End    C→S  Enc([2][u32 fileIndex],                           "ob-screen-file")
    //      Ack    S→C  Enc([3][u32 fileIndex][u8 ok],                    "ob-screen-file")
    // Files transfer sequentially (Begin/Chunk…/End per file); the peer writes
    // each completed file to its Downloads\OpenBorders after a SHA-256 check.

    /// <summary>Remote file browser: top-level listing of the share root
    /// (the drop folder) as JSON — the viewer's Files… dialog renders it.</summary>
    void SendFileList(NetworkStream ns, object sendLock)
    {
        try
        {
            string root = EffectiveDropDir;
            Directory.CreateDirectory(root);
            var items = Directory.EnumerateFiles(root)
                .Select(p => new FileInfo(p))
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Select(f => new { n = f.Name, s = f.Length, t = f.LastWriteTimeUtc.Ticks })
                .ToList();
            byte[] blob = _crypto.Encrypt(JsonSerializer.SerializeToUtf8Bytes(items), AadFileList);
            lock (sendLock) { WriteLen(ns, blob.Length); ns.Write(blob, 0, blob.Length); }
        }
        catch (Exception ex) { StatusMessage?.Invoke("file list failed: " + ex.Message); }
    }

    void HandleFileDropMeta(FileDrop drop, byte[] msg, NetworkStream ns, object sendLock)
    {
        byte type = msg[0];
        if (type == 1) // Begin
        {
            if (msg.Length < 9) { SendFileAck(ns, sendLock, 0, false); return; }
            uint idx = BitConverter.ToUInt32(msg, 1);
            uint nameLen = BitConverter.ToUInt32(msg, 5);
            if (nameLen == 0 || nameLen > 1024 || msg.Length < 49 + (int)nameLen)
            {
                StatusMessage?.Invoke("file drop refused: malformed begin");
                SendFileAck(ns, sendLock, idx, false);
                return;
            }
            string rawName = System.Text.Encoding.UTF8.GetString(msg, 9, (int)nameLen);
            long size = BitConverter.ToInt64(msg, 9 + (int)nameLen);
            byte[] hash = msg.AsSpan(17 + (int)nameLen, 32).ToArray();
            string safe = SanitizeDropName(rawName);
            if (safe.Length == 0 || size <= 0 || size > MaxFileDropBytes)
            {
                StatusMessage?.Invoke($"file drop refused: '{rawName}' ({size} bytes)");
                SendFileAck(ns, sendLock, idx, false);
                return;
            }
            drop.Name = safe;
            drop.Size = size;
            drop.Hash = hash;
            drop.Buf = new MemoryStream();
            StatusMessage?.Invoke($"file drop started: '{safe}' ({size} bytes)");
        }
        else if (type == 2) // End
        {
            uint idx = msg.Length >= 5 ? BitConverter.ToUInt32(msg, 1) : 0;
            FinishFileDrop(drop, ns, sendLock, idx);
        }
        // type 3 (ack) is S→C only — ignored if one ever shows up here.
    }

    void HandleFileDropChunk(FileDrop drop, byte[] msg)
    {
        if (drop.Buf == null || msg.Length < 4) return; // stray chunk with no Begin
        uint chunkLen = BitConverter.ToUInt32(msg, 0);
        if (chunkLen == 0 || chunkLen > MaxFileChunkLen || msg.Length < 4 + chunkLen) return;
        if (drop.Buf.Length + chunkLen > MaxFileDropBytes)
        {
            StatusMessage?.Invoke("file drop aborted: exceeded size cap");
            drop.Buf?.Dispose();
            drop.Buf = null;
            return;
        }
        drop.Buf.Write(msg, 4, (int)chunkLen);
    }

    void FinishFileDrop(FileDrop drop, NetworkStream ns, object sendLock, uint fileIndex)
    {
        bool ok = false;
        try
        {
            if (drop.Buf != null && drop.Hash != null && drop.Size > 0)
            {
                byte[] data = drop.Buf.ToArray();
                if (data.LongLength != drop.Size)
                    StatusMessage?.Invoke($"file drop '{drop.Name}' rejected: size mismatch ({data.LongLength} != {drop.Size})");
                else if (!SHA256.HashData(data).AsSpan().SequenceEqual(drop.Hash))
                    StatusMessage?.Invoke($"file drop '{drop.Name}' rejected: hash mismatch");
                else
                {
                    string dest = UniqueDropPath(ResolveDropDir(), drop.Name!);
                    File.WriteAllBytes(dest, data);
                    ok = true;
                    StatusMessage?.Invoke($"file drop received: '{Path.GetFileName(dest)}' ({data.LongLength} bytes)");
                }
            }
            else
            {
                StatusMessage?.Invoke("file drop rejected: incomplete transfer");
            }
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke($"file drop failed: {ex.Message}");
        }
        finally
        {
            drop.Buf?.Dispose();
            drop.Buf = null;
            drop.Name = null;
            drop.Hash = null;
            drop.Size = -1;
        }
        SendFileAck(ns, sendLock, fileIndex, ok);
    }

    void SendFileAck(NetworkStream ns, object sendLock, uint fileIndex, bool ok)
    {
        try
        {
            byte[] msg = new byte[6]; // [3][u32 fileIndex][u8 ok]
            msg[0] = 3;
            BitConverter.TryWriteBytes(msg.AsSpan(1), fileIndex);
            msg[5] = (byte)(ok ? 1 : 0);
            byte[] blob = _crypto.Encrypt(msg, AadFile);
            lock (sendLock)
            {
                WriteLen(ns, blob.Length);
                ns.Write(blob, 0, blob.Length);
            }
        }
        catch { /* peer vanished */ }
    }

    /// <summary>Latency-probe echo: send the timestamped payload straight
    /// back under the ping AAD; the viewer computes RTT from its own clock.</summary>
    void SendPingEcho(NetworkStream ns, byte[] payload, object sendLock)
    {
        try
        {
            byte[] blob = _crypto.Encrypt(payload, AadPing);
            lock (sendLock)
            {
                WriteLen(ns, blob.Length);
                ns.Write(blob, 0, blob.Length);
            }
        }
        catch { /* peer vanished */ }
    }

    string ResolveDropDir() => FileDropDirectory
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                       "Downloads", "OpenBorders");

    /// <summary>Effective drop folder (configured value, or the default
    /// Downloads\OpenBorders). Used by the tray's "open folder" balloon action.</summary>
    public string EffectiveDropDir => ResolveDropDir();

    /// <summary>Strip directories, replace invalid chars, trim Win32-hostile
    /// trailing dots/spaces, cap length, and neutralize reserved device names.
    /// A dropped file must never escape the drop directory. (internal: the
    /// self-test asserts the traversal defenses directly.)</summary>
    internal static string SanitizeDropName(string raw)
    {
        string name = Path.GetFileName(raw.Replace('\\', '/'));
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.', ' ');
        if (name.Length == 0 || name is "." or "..") return "";
        if (name.Length > 200) name = name[..200];
        string stem = Path.GetFileNameWithoutExtension(name).ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL"
            or "COM0" or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT0" or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9")
            name = "_" + name;
        return name;
    }

    static string UniqueDropPath(string dir, string name)
    {
        Directory.CreateDirectory(dir);
        string dest = Path.Combine(dir, name);
        if (!File.Exists(dest)) return dest;
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        for (int i = 1; i < 1000; i++)
        {
            dest = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(dest)) return dest;
        }
        return Path.Combine(dir, $"{stem}_{DateTime.UtcNow:yyyyMMddHHmmssfff}{ext}");
    }

    /// <summary>Per-connection assembly state for one in-flight file drop.</summary>
    sealed class FileDrop
    {
        public string? Name;
        public long Size = -1;
        public byte[]? Hash;
        public MemoryStream? Buf;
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
        lock (_capturesLock)
        {
            foreach (MonitorCapture cap in _captures.Values)
                try { cap.Dispose(); } catch { }
            _captures.Clear();
        }
        _exportReader.Dispose();
    }
}