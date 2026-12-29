using System.Security.Cryptography;
using System.Text;
using OpenBorders.Protocol;

namespace OpenBorders.Core;

/// <summary>
/// Clipboard sharing across the grid (last-writer-wins, pull-based).
///
/// Flow: a clipboard change is announced (format/size/hash) to every peer;
/// peers whose applied-hash differs request the data from the announcer;
/// the announcer streams it in 256 KiB chunks; receivers apply it to their
/// local clipboard with an echo guard so applied changes never re-announce.
///
/// The original MWB does something similar over a second TCP port (15100)
/// with a ShakeHand header and an Explorer drag-drop relay on top; we keep
/// one connection per peer and drop the drag-drop relay in v1 (see
/// MODDING.md — it is the most intricate part of the original and the first
/// thing to add if file drag-drop across machines is wanted).
///
/// THREADING + CHANGE DETECTION: all clipboard COM lives on one dedicated STA
/// thread created by Start(). That thread polls the local clipboard every
/// ~350 ms (cheap format checks + read + SHA-256 compare) and processes
/// queued actions (remote applies, self-test pushes) between polls.
///
/// Why polling instead of an AddClipboardFormatListener message-only window
/// (what MWB uses): the window approach needs a registered window class and
/// a hand-rolled message pump on the worker thread, and it failed to create
/// its window in testing (RegisterClassEx/CreateWindowEx error 87 in the
/// headless self-test context) for reasons not worth chasing — polling has
/// zero Win32 surface, behaves identically under Application.Run and
/// headless, and 350 ms latency is imperceptible for last-writer-wins text
/// sync. Upgrade path if event-driven detection is ever wanted: create the
/// listener window ON THE UI THREAD (where Application.Run pumps its
/// messages) and forward WM_CLIPBOARDUPDATE into TryReadLocalClipboard —
/// everything else in this class stays the same.
/// </summary>
public sealed class ClipboardSync : IDisposable
{
    private const int PollIntervalMs = 350;
    private const int ChunkSize = 256 * 1024;
    private const int MaxTextBytes = 4 * 1024 * 1024;
    private const int MaxImageBytes = 32 * 1024 * 1024;

    private readonly AppConfig _cfg;
    private readonly Session _session;
    private readonly object _contentLock = new();

    // STA worker
    private Thread? _staThread;
    private volatile bool _running;
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _staActions = new();

    /// <summary>When false, the poll loop skips clipboard reads (self-test
    /// uses this so synthetic pushes aren't clobbered by real-clipboard
    /// reads). Queued actions are still processed.</summary>
    public bool PollingEnabled { get; set; } = true;

    // local clipboard state (guarded by _contentLock; written on the STA thread)
    private uint _localFormat;            // 0 = none, ClipboardFormats.Text/Image
    private byte[]? _localContent;
    private ulong _localHash;
    private ulong _lastAppliedHash = 1;   // echo guard: hash of last applied content
    private volatile bool _applyingRemote;

    // inbound transfer assembly (mesh threads)
    private readonly Dictionary<uint, Transfer> _incoming = new();
    private readonly object _incomingLock = new();
    private sealed class Transfer
    {
        public uint Format;
        public ulong Hash;
        public byte[]?[] Chunks = Array.Empty<byte[]?>();
        public uint Expected;
    }

    /// <summary>Hash of the last clipboard content applied from a peer
    /// (verification hook for the self-test; also useful for debugging).</summary>
    public ulong LastAppliedHash => _lastAppliedHash;

    public ClipboardSync(AppConfig cfg, Session session)
    {
        _cfg = cfg;
        _session = session;
    }

    // ------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------

    public void Start()
    {
        if (_running) return;
        _running = true;
        _staThread = new Thread(StaMain) { IsBackground = true, Name = "OpenBorders-Clipboard" };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();
        Session.Log("clipboard sync started (STA poll thread)");
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        try { _staThread?.Join(2000); } catch { }
        _staThread = null;
        Session.Log("clipboard sync stopped");
    }

    public void Dispose() => Stop();

    /// <summary>The STA worker: seeds local state, then loops — draining
    /// queued actions and polling the clipboard until stopped.</summary>
    private void StaMain()
    {
        // Seed from whatever is currently on the clipboard so a fresh machine
        // doesn't immediately announce stale content.
        TryReadLocalClipboard(announce: false);

        while (_running)
        {
            // 1. Run queued actions (remote applies, self-test pushes).
            while (_staActions.TryDequeue(out Action? act))
            {
                try { act(); }
                catch (Exception ex) { Session.Log("clipboard action failed: " + ex.Message); }
            }

            // 2. Poll the local clipboard for changes (announces if new).
            if (PollingEnabled)
                TryReadLocalClipboard(announce: true);

            Thread.Sleep(PollIntervalMs);
        }
    }

    private void PostToSta(Action act) => _staActions.Enqueue(act);

    // ------------------------------------------------------------------
    // Local clipboard changes (STA thread only)
    // ------------------------------------------------------------------

    private void TryReadLocalClipboard(bool announce)
    {
        if (!_running || _applyingRemote) return;
        try
        {
            if (System.Windows.Forms.Clipboard.ContainsText())
            {
                string text = System.Windows.Forms.Clipboard.GetText();
                byte[] bytes = Encoding.Unicode.GetBytes(text);
                if (bytes.Length > MaxTextBytes) return;
                ulong hash = HashOf(bytes);
                lock (_contentLock)
                {
                    // Skip if we already have this content, or if it's what we
                    // just applied from a peer (echo guard). OR, not AND:
                    // either match means "nothing new to announce".
                    if (hash == _localHash || hash == _lastAppliedHash) return;
                    _localFormat = ClipboardFormats.Text;
                    _localContent = bytes;
                    _localHash = hash;
                }
                if (announce) Announce(ClipboardFormats.Text, (ulong)bytes.Length, hash);
                return;
            }
            if (System.Windows.Forms.Clipboard.ContainsImage())
            {
                using System.Drawing.Image? img = System.Windows.Forms.Clipboard.GetImage();
                if (img == null) return;
                byte[] bytes;
                using (MemoryStream ms = new())
                {
                    img.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    bytes = ms.ToArray();
                }
                if (bytes.Length > MaxImageBytes) return;
                ulong hash = HashOf(bytes);
                lock (_contentLock)
                {
                    if (hash == _localHash || hash == _lastAppliedHash) return; // see text branch
                    _localFormat = ClipboardFormats.Image;
                    _localContent = bytes;
                    _localHash = hash;
                }
                if (announce) Announce(ClipboardFormats.Image, (ulong)bytes.Length, hash);
            }
        }
        catch (Exception ex)
        {
            // Clipboard busy (another app holding it open) is normal — skip.
            Session.Log($"clipboard read failed: {ex.Message}");
        }
    }

    private static ulong HashOf(byte[] data)
    {
        byte[] hash = SHA256.HashData(data);
        return BitConverter.ToUInt64(hash, 0);
    }

    private void Announce(uint format, ulong size, ulong hash)
    {
        Packet p = Packet.Create(PacketType.ClipboardAnnounce, _cfg.MachineId, MachineIds.All);
        p.CbFormat = format;
        p.CbSize = size;
        p.CbHash = hash;
        try { _session.BroadcastClipboard(p); } catch { }
        Session.Log($"clipboard announce: format={format} size={size}");
    }

    // ------------------------------------------------------------------
    // Incoming protocol messages (mesh threads; clipboard work is posted
    // to the STA thread)
    // ------------------------------------------------------------------

    public void HandlePacket(Packet p)
    {
        switch (p.Type)
        {
            case PacketType.ClipboardAnnounce:
                lock (_contentLock)
                {
                    if (p.CbHash == _lastAppliedHash || p.CbHash == _localHash) return; // already have it
                }
                // Ask the announcer for the data.
                Packet req = Packet.Create(PacketType.ClipboardRequest, _cfg.MachineId, p.Src);
                req.CbFormat = p.CbFormat;
                req.CbSize = p.CbSize;
                req.CbHash = p.CbHash;
                _session.SendClipboard(req, p.Src);
                break;

            case PacketType.ClipboardRequest:
                ServeClipboardRequest(p);
                break;

            case PacketType.ClipboardData:
                AccumulateChunk(p);
                break;

            case PacketType.ClipboardEnd:
                CompleteTransfer(p);
                break;
        }
    }

    private void ServeClipboardRequest(Packet req)
    {
        byte[]? content;
        uint format;
        lock (_contentLock)
        {
            if (_localContent == null || _localHash != req.CbHash)
            {
                // Don't have this content (yet) — tell the requester so it can
                // retry after a re-read; poll will pick up real changes.
                Packet end = Packet.Create(PacketType.ClipboardEnd, _cfg.MachineId, req.Src);
                end.CbFormat = req.CbFormat;
                end.CbHash = req.CbHash;
                end.PData = 0; // fail this round
                _session.SendClipboard(end, req.Src);
                return;
            }
            content = _localContent;
            format = _localFormat;
        }

        uint totalChunks = (uint)Math.Ceiling(content!.Length / (double)ChunkSize);
        if (totalChunks == 0) totalChunks = 1;
        for (uint i = 0; i < totalChunks; i++)
        {
            int off = (int)((uint)i * ChunkSize);
            int len = (int)Math.Min(ChunkSize, content.Length - off);
            byte[] chunk = new byte[len];
            Array.Copy(content, off, chunk, 0, len);

            Packet pkt = Packet.Create(PacketType.ClipboardData, _cfg.MachineId, req.Src);
            pkt.CbFormat = format;
            pkt.ChunkIndex = i;
            pkt.TotalChunks = totalChunks;
            pkt.CbSize = (ulong)content.Length;
            pkt.CbHash = req.CbHash;
            pkt.Chunk = chunk;
            _session.SendClipboard(pkt, req.Src);
        }

        Packet endPkt = Packet.Create(PacketType.ClipboardEnd, _cfg.MachineId, req.Src);
        endPkt.CbFormat = format;
        endPkt.CbHash = req.CbHash;
        endPkt.PData = 1;
        _session.SendClipboard(endPkt, req.Src);
        Session.Log($"clipboard served to {req.Src}: format={format} size={content.Length}");
    }

    private void AccumulateChunk(Packet p)
    {
        lock (_incomingLock)
        {
            if (!_incoming.TryGetValue(p.Src, out Transfer? t) ||
                t.Format != p.CbFormat || t.Hash != p.CbHash)
            {
                t = new Transfer
                {
                    Format = p.CbFormat,
                    Hash = p.CbHash,
                    Expected = p.TotalChunks,
                    Chunks = new byte[p.TotalChunks][]!,
                };
                _incoming[p.Src] = t;
            }
            if (p.ChunkIndex < (uint)t.Chunks.Length)
                t.Chunks[p.ChunkIndex] = p.Chunk;
        }
    }

    private void CompleteTransfer(Packet p)
    {
        Transfer? t;
        lock (_incomingLock)
        {
            _incoming.TryGetValue(p.Src, out t);
            _incoming.Remove(p.Src);
        }
        if (t == null || p.PData == 0 || p.CbHash != t.Hash) return; // failed or mismatched

        byte[]? content = null;
        if (t.Chunks != null)
        {
            int total = 0;
            foreach (byte[]? c in t.Chunks)
            {
                if (c == null) return; // incomplete transfer
                total += c.Length;
            }
            content = new byte[total];
            int off = 0;
            foreach (byte[]? c in t.Chunks) { Array.Copy(c!, 0, content, off, c!.Length); off += c!.Length; }
        }
        if (content == null) return;

        byte[] finalContent = content;
        uint format = t.Format;
        ulong hash = t.Hash;
        PostToSta(() => ApplyRemoteClipboard(format, hash, finalContent));
    }

    private void ApplyRemoteClipboard(uint format, ulong hash, byte[] content)
    {
        try
        {
            _applyingRemote = true;
            _lastAppliedHash = hash; // set BEFORE touching the clipboard (echo guard)
            if (format == ClipboardFormats.Text)
            {
                string text = Encoding.Unicode.GetString(content).TrimEnd('\0');
                System.Windows.Forms.Clipboard.SetText(text);
            }
            else if (format == ClipboardFormats.Image)
            {
                using MemoryStream ms = new(content);
                using System.Drawing.Image img = System.Drawing.Image.FromStream(ms);
                System.Windows.Forms.Clipboard.SetImage(img);
            }
            lock (_contentLock)
            {
                _localFormat = format;
                _localContent = content;
                _localHash = hash;
            }
            Session.Log($"clipboard applied from peer: format={format} size={content.Length}");
        }
        catch (Exception ex)
        {
            Session.Log($"clipboard apply failed: {ex.Message}");
        }
        finally
        {
            _applyingRemote = false;
        }
    }

    // ------------------------------------------------------------------
    // Self-test hook
    // ------------------------------------------------------------------

    /// <summary>Self-test hook: treat `text` as a fresh local clipboard
    /// change and announce it (without touching the system clipboard).
    /// Needed because the self-test's two sessions share one system
    /// clipboard, which would make the poll-based path untestable.</summary>
    public void SelfTestPush(string text)
    {
        PostToSta(() =>
        {
            byte[] bytes = Encoding.Unicode.GetBytes(text);
            ulong hash = HashOf(bytes);
            lock (_contentLock)
            {
                _localFormat = ClipboardFormats.Text;
                _localContent = bytes;
                _localHash = hash;
            }
            Announce(ClipboardFormats.Text, (ulong)bytes.Length, hash);
        });
    }
}