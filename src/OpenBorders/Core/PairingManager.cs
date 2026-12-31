using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenBorders.Protocol;

namespace OpenBorders.Core;

/// <summary>
/// LAN pairing + key distribution — the "open authenticate temporary" window.
///
/// The problem this solves: the security key used to be typed into every
/// machine by hand, and rotating it meant re-typing it everywhere. Now:
///
///   HOST:  tray -> "Pair new PC..." opens a time-boxed window (default
///          120 s). The machine broadcasts UDP probes-offers on port 15201.
///          Optionally the key is rotated FIRST (tray/menu checkbox), so the
///          window distributes the NEW key to everyone that joins.
///   JOIN:  tray -> "Join a PC..." broadcasts a probe; machines with an open
///          window answer with a unicast offer. Picking one sends a join
///          request carrying an ephemeral ECDH (P-256) public key.
///   GRANT: the host wraps {key, ids, ports} in AES-256-GCM under an
///          HKDF-SHA256(ECDH secret, pairId) key and unicasts it back. The
///          joiner verifies the nonce echo, applies the config, and restarts
///          its mesh — no typing anywhere.
///
/// Trust model: the pairing WINDOW is the authentication ("open" — anyone on
/// the LAN running OpenBorders can join while it is open; "temporary" — it
/// is time-boxed and only starts from a physical click on the host machine).
/// Joiners are listed live on the host and each grant is bound to the
/// joiner's nonce + ephemeral key (no replay, no MITM without the window).
///
/// Wire discovery uses probe->offer instead of passive offer listening so
/// joining machines never need to bind port 15201 themselves (no conflicts,
/// no eavesdropping by machines that aren't pairing).
///
/// All crypto lives in <see cref="PairingCrypto"/> (static, unit-testable
/// without sockets — see SelfTest step 9).
/// </summary>
public sealed class PairingManager : IDisposable
{
    public const int UdpPort = 15201;
    public const int DefaultWindowSeconds = 120;
    public const int MessageVersion = 2;

    private readonly AppConfig _cfg;          // HOST-side config (the pairing machine)
    private readonly string _pairId;
    private readonly object _joinsLock = new();
    private readonly List<PairingJoinRequest> _joins = new();
    private UdpClient? _udp;
    private Thread? _loopThread;
    private CancellationTokenSource? _cts;
    private volatile bool _running;
    private DateTime _windowEndsUtc;

    /// <summary>Fired on the host loop thread after each join is processed
    /// (approved or denied) — UI must marshal.</summary>
    public event Action<PairingJoinRequest>? JoinProcessed;
    /// <summary>Fired on the host loop thread when the window closes.</summary>
    public event Action? WindowClosed;

    public string PairId => _pairId;
    public bool IsRunning => _running;
    public DateTime WindowEndsUtc => _windowEndsUtc;
    public IReadOnlyList<PairingJoinRequest> Joins
    {
        get { lock (_joinsLock) return _joins.ToList(); }
    }
    /// <summary>Number of joiners successfully granted so far.</summary>
    public int ApprovedCount
    {
        get { lock (_joinsLock) return _joins.Count(j => j.Approved); }
    }

    public PairingManager(AppConfig cfg)
    {
        _cfg = cfg;
        _pairId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
    }

    // ------------------------------------------------------------------
    // Host side
    // ------------------------------------------------------------------

    /// <summary>
    /// Start the pairing window. <paramref name="newKey"/> is the key
    /// joiners will receive (already saved into _cfg by the caller when it
    /// was rotated). Broadcasts probe responses/offers every 2 s until the
    /// window expires; auto-approves joins (the window itself is the
    /// authentication) and unicasts each grant back.
    /// </summary>
    public void StartHost(string newKey, bool rotatesKey, int windowSeconds, Action<string> log)
    {
        if (_running) throw new InvalidOperationException("pairing window already running");
        _windowEndsUtc = DateTime.UtcNow.AddSeconds(Math.Max(10, windowSeconds));
        _cts = new CancellationTokenSource();
        _running = true;

        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.EnableBroadcast = true;
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, UdpPort));

        _loopThread = new Thread(() => HostLoop(newKey, rotatesKey, log))
        {
            IsBackground = true,
            Name = "Pairing-host",
        };
        _loopThread.Start();
        log($"pairing window OPEN for {windowSeconds}s (pairId {_pairId}, key {(rotatesKey ? "ROTATED" : "unchanged")})");
    }

    /// <summary>Stop the window early (idempotent).</summary>
    public void Stop()
    {
        if (!_running) return;
        _running = false;
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); } catch { }
    }

    private void HostLoop(string newKey, bool rotatesKey, Action<string> log)
    {
        UdpClient udp = _udp!;
        IPEndPoint anyRemote = new(IPAddress.Any, 0);
        while (_running && DateTime.UtcNow < _windowEndsUtc)
        {
            // Drain inbound (probes + joins) for up to 2s between offers.
            DateTime until = DateTime.UtcNow.AddSeconds(2);
            while (_running && DateTime.UtcNow < until && DateTime.UtcNow < _windowEndsUtc)
            {
                if (udp.Available > 0)
                {
                    try
                    {
                        byte[] data = udp.Receive(ref anyRemote);
                        HandleProbeOrJoin(udp, anyRemote, data, newKey, rotatesKey, log);
                    }
                    catch (Exception ex)
                    {
                        if (_running) log($"pairing receive error: {ex.Message}");
                    }
                }
                Thread.Sleep(50);
            }
        }
        _running = false;
        log("pairing window closed");
        try { WindowClosed?.Invoke(); } catch { }
    }

    private void HandleProbeOrJoin(UdpClient udp, IPEndPoint remote, byte[] data,
        string newKey, bool rotatesKey, Action<string> log)
    {
        PairMessage? msg;
        try { msg = JsonSerializer.Deserialize<PairMessage>(data, JsonOpts); }
        catch { return; } // not ours / garbage
        if (msg == null || msg.V != MessageVersion) return;

        switch (msg.T)
        {
            case "probe":
                // Someone is scanning: answer with a unicast offer.
                SendJson(udp, remote, new PairMessage
                {
                    V = MessageVersion,
                    T = "offer",
                    PairId = _pairId,
                    Name = _cfg.MachineName,
                    HostId = (int)_cfg.MachineId,
                    Port = _cfg.Port,
                    Ver = Packet.ProtocolVersion,
                    WindowEnds = _windowEndsUtc.ToString("O"),
                    Rotate = rotatesKey,
                });
                break;

            case "join":
                HandleJoin(udp, remote, msg, newKey, rotatesKey, log);
                break;
        }
    }

    private void HandleJoin(UdpClient udp, IPEndPoint remote, PairMessage msg,
        string newKey, bool rotatesKey, Action<string> log)
    {
        PairingJoinRequest req = new()
        {
            Name = msg.Name ?? "?",
            Endpoint = remote.Address.ToString(),
            ReceivedUtc = DateTime.UtcNow,
        };

        try
        {
            if (msg.PairId != _pairId) throw new PairingException("pairId mismatch (stale scan?)");
            if (msg.Ver != Packet.ProtocolVersion) throw new PairingException($"protocol v{msg.Ver} != v{Packet.ProtocolVersion}");
            if (string.IsNullOrEmpty(msg.Pub)) throw new PairingException("missing ephemeral public key");
            if (msg.Ts is not long ts || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts) > 120_000)
                throw new PairingException("timestamp out of range");

            byte[] joinPub = Convert.FromBase64String(msg.Pub);

            // ---- id + cell assignment (host is authoritative for the grid) ----
            uint assignedId;
            int cellX, cellY;
            lock (_joinsLock)
            {
                // Re-pair of a known machine (same endpoint): keep its id/cell.
                NeighborConfig? existing = _cfg.Neighbors.FirstOrDefault(
                    n => n.Host.Trim() == remote.Address.ToString() || n.Name == req.Name);
                if (existing != null && existing.IsConfigured)
                {
                    assignedId = existing.MachineId;
                    (cellX, cellY) = (existing.GridX, existing.GridY);
                    existing.Name = req.Name;
                    existing.Port = (uint)(msg.MyPort ?? 0);
                }
                else
                {
                    assignedId = AssignMachineId();
                    if (assignedId == 0) throw new PairingException("grid full: no free machine id (max 254)");
                    (int fx, int fy)? freeCell = FirstFreeCell();
                    if (freeCell == null) throw new PairingException("grid full: all matrix positions taken (remove a machine first)");
                    (cellX, cellY) = freeCell.Value;
                    _cfg.Neighbors.Add(new NeighborConfig
                    {
                        GridX = cellX,
                        GridY = cellY,
                        MachineId = assignedId,
                        Host = remote.Address.ToString(),
                        Name = req.Name,
                        Port = (uint)(msg.MyPort ?? 0),
                    });
                }
                _cfg.Save();
            }
            req.AssignedId = assignedId;
            req.Approved = true;

            // ---- ECDH + wrapped grant ----
            using ECDiffieHellman hostEx = PairingCrypto.NewEphemeral();
            byte[] wrapKey = PairingCrypto.DeriveWrapKey(hostEx, joinPub, _pairId);
            string nonce = msg.Nonce ?? "";
            JoinGrant grant = new()
            {
                Key = newKey,
                HostId = _cfg.MachineId,
                HostName = _cfg.MachineName,
                Port = _cfg.Port,
                AssignedId = assignedId,
                Rotated = rotatesKey,
                GridX = cellX,
                GridY = cellY,
            };
            byte[] wrapped = PairingCrypto.Wrap(wrapKey,
                PairingCrypto.AadFor(_pairId, nonce),
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(grant, JsonOpts)));

            SendJson(udp, remote, new PairMessage
            {
                V = MessageVersion,
                T = "grant",
                PairId = _pairId,
                Nonce = nonce,
                HostPub = Convert.ToBase64String(PairingCrypto.ExportPublic(hostEx)),
                Wrap = Convert.ToBase64String(wrapped),
            });

            log($"pairing: granted {req.Name} ({req.Endpoint}) as machine {assignedId} at cell ({cellX},{cellY})");
        }
        catch (Exception ex)
        {
            req.Approved = false;
            req.Error = ex is PairingException ? ex.Message : $"internal error: {ex.Message}";
            log($"pairing: DENIED {req.Name} ({req.Endpoint}): {req.Error}");
            try
            {
                SendJson(udp, remote, new PairMessage
                {
                    V = MessageVersion, T = "deny", PairId = msg.PairId ?? _pairId, Reason = req.Error,
                });
            }
            catch { }
        }
        finally
        {
            lock (_joinsLock) _joins.Add(req);
            try { JoinProcessed?.Invoke(req); } catch { }
        }
    }

    private uint AssignMachineId()
    {
        var used = new HashSet<uint> { _cfg.MachineId };
        foreach (NeighborConfig n in _cfg.Neighbors)
            if (n.IsConfigured) used.Add(n.MachineId);
        for (uint id = 1; id <= MachineIds.Max; id++)
            if (!used.Contains(id)) return id;
        return 0;
    }

    /// <summary>First free matrix cell in placement-preference order: the
    /// legacy v2.0.0 sides (Left, Right, Up, Down) first, then the four
    /// corners, then the outer-row cells. The editor lattice is x:-2..2,
    /// y:-1..1 — 14 placeable cells around this machine.</summary>
    private (int X, int Y)? FirstFreeCell()
    {
        var used = new HashSet<(int, int)>(
            _cfg.Neighbors.Where(n => n.IsConfigured).Select(n => (n.GridX, n.GridY)));
        (int, int)[] order =
        {
            (-1, 0), (1, 0), (0, -1), (0, 1),
            (-1, -1), (1, -1), (-1, 1), (1, 1),
            (-2, 0), (2, 0), (-2, -1), (2, -1), (-2, 1), (2, 1),
        };
        foreach ((int x, int y) in order)
            if (!used.Contains((x, y))) return (x, y);
        return null;
    }

    // ------------------------------------------------------------------
    // Joiner side
    // ------------------------------------------------------------------

    /// <summary>
    /// Scan the LAN for pairing windows: broadcast probes, collect unicast
    /// offers until <paramref name="timeoutMs"/> elapses. Binds an ephemeral
    /// UDP port (never 15201 — that belongs to hosting machines).
    /// <paramref name="name"/> rides along in the probe so hosts can tell
    /// WHO is scanning (additive JSON field; old hosts ignore it).
    /// </summary>
    public static List<PairOffer> ScanForOffers(int timeoutMs = 4000, string? name = null)
    {
        List<PairOffer> offers = new();
        using UdpClient udp = new(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.ReceiveTimeout = 500;

        PairMessage probe = new() { V = MessageVersion, T = "probe", Name = name };
        byte[] probeBytes = JsonSerializer.SerializeToUtf8Bytes(probe, JsonOpts);
        IPEndPoint broadcast = new(IPAddress.Broadcast, UdpPort);

        DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        udp.Send(probeBytes, probeBytes.Length, broadcast);
        var seen = new HashSet<string>();
        while (DateTime.UtcNow < end)
        {
            try
            {
                IPEndPoint remote = new(IPAddress.Any, 0);
                byte[] data = udp.Receive(ref remote);
                PairMessage? msg = JsonSerializer.Deserialize<PairMessage>(data, JsonOpts);
                if (msg == null || msg.V != MessageVersion || msg.T != "offer") continue;
                if (msg.PairId == null || !DateTime.TryParse(msg.WindowEnds, null, System.Globalization.DateTimeStyles.RoundtripKind, out _))
                    continue;
                string dedupe = msg.PairId + "|" + remote.Address;
                if (!seen.Add(dedupe)) continue;
                offers.Add(new PairOffer
                {
                    PairId = msg.PairId,
                    Name = msg.Name ?? remote.Address.ToString(),
                    HostId = (uint)(msg.HostId ?? 0),
                    Port = msg.Port ?? AppConfig.DefaultPort,
                    ProtocolVer = msg.Ver ?? 0,
                    WindowEndsRaw = msg.WindowEnds ?? "",
                    RotatesKey = msg.Rotate ?? false,
                    Endpoint = remote,
                });
            }
            catch (SocketException) { /* receive timeout — keep scanning */ }
            catch (ObjectDisposedException) { break; }
        }
        // One more probe near the end in case a window opened late.
        try { udp.Send(probeBytes, probeBytes.Length, broadcast); } catch { }
        Thread.Sleep(400);
        try
        {
            IPEndPoint remote = new(IPAddress.Any, 0);
            while (udp.Available > 0)
            {
                byte[] data = udp.Receive(ref remote);
                PairMessage? msg = JsonSerializer.Deserialize<PairMessage>(data, JsonOpts);
                if (msg == null || msg.V != MessageVersion || msg.T != "offer" || msg.PairId == null) continue;
                string dedupe = msg.PairId + "|" + remote.Address;
                if (seen.Add(dedupe))
                    offers.Add(new PairOffer
                    {
                        PairId = msg.PairId,
                        Name = msg.Name ?? remote.Address.ToString(),
                        HostId = (uint)(msg.HostId ?? 0),
                        Port = msg.Port ?? AppConfig.DefaultPort,
                        ProtocolVer = msg.Ver ?? 0,
                        WindowEndsRaw = msg.WindowEnds ?? "",
                        RotatesKey = msg.Rotate ?? false,
                        Endpoint = remote,
                    });
            }
        }
        catch { }
        return offers;
    }

    /// <summary>
    /// Join the machine at <paramref name="hostEndpoint"/>: send a join with
    /// an ephemeral ECDH key, wait for the grant, verify it, and apply
    /// key/id/neighbor to <paramref name="myCfg"/> (NOT saved — the caller
    /// saves and restarts the session). Returns (ok, message, grant).
    /// </summary>
    public static (bool ok, string message, JoinGrant? grant) JoinAt(
        IPEndPoint hostEndpoint, PairOffer offer, AppConfig myCfg, string myName, int myPort)
    {
        try
        {
            using ECDiffieHellman joinEx = PairingCrypto.NewEphemeral();
            string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

            PairMessage join = new()
            {
                V = MessageVersion,
                T = "join",
                PairId = offer.PairId,
                Ver = Packet.ProtocolVersion, // host rejects mismatches — send OURS
                Name = myName,
                CurId = (int)myCfg.MachineId,
                Pub = Convert.ToBase64String(PairingCrypto.ExportPublic(joinEx)),
                Nonce = nonce,
                MyPort = myPort,
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            byte[] joinBytes = JsonSerializer.SerializeToUtf8Bytes(join, JsonOpts);

            using UdpClient udp = new(AddressFamily.InterNetwork);
            udp.Client.ReceiveTimeout = 10_000;
            udp.Send(joinBytes, joinBytes.Length, hostEndpoint);

            // Wait for grant/deny (retry the join once on a hiccup).
            PairMessage? reply = null;
            DateTime end = DateTime.UtcNow.AddSeconds(11);
            bool resent = false;
            while (DateTime.UtcNow < end && reply == null)
            {
                try
                {
                    IPEndPoint remote = new(IPAddress.Any, 0);
                    byte[] data = udp.Receive(ref remote);
                    PairMessage? msg = JsonSerializer.Deserialize<PairMessage>(data, JsonOpts);
                    if (msg == null || msg.V != MessageVersion) continue;
                    if (msg.T == "grant" || msg.T == "deny") reply = msg;
                }
                catch (SocketException)
                {
                    if (!resent && DateTime.UtcNow < end)
                    {
                        resent = true;
                        try { udp.Send(joinBytes, joinBytes.Length, hostEndpoint); } catch { }
                    }
                }
            }

            if (reply == null)
                return (false, "no answer from the pairing window (timeout). Is it still open?", null);
            if (reply.T == "deny")
                return (false, $"host refused: {reply.Reason ?? "(no reason given)"}", null);
            if (reply.PairId != offer.PairId)
                return (false, "pairId mismatch in grant", null);
            if (reply.Nonce != nonce)
                return (false, "grant nonce mismatch (replay or corruption)", null);
            if (string.IsNullOrEmpty(reply.Wrap) || string.IsNullOrEmpty(reply.HostPub))
                return (false, "malformed grant", null);

            byte[] hostPub = Convert.FromBase64String(reply.HostPub);
            byte[] wrapKey = PairingCrypto.DeriveWrapKey(joinEx, hostPub, offer.PairId);
            byte[]? plain = PairingCrypto.Unwrap(wrapKey, PairingCrypto.AadFor(offer.PairId, nonce),
                Convert.FromBase64String(reply.Wrap));
            if (plain == null)
                return (false, "grant failed authentication (wrong window key or tampering)", null);

            JoinGrant? grant = JsonSerializer.Deserialize<JoinGrant>(plain, JsonOpts);
            if (grant == null || string.IsNullOrWhiteSpace(grant.Key) || grant.AssignedId == 0)
                return (false, "grant payload invalid", null);

            // ---- apply to config (caller saves + restarts) ----
            myCfg.Key = grant.Key;
            myCfg.MachineId = grant.AssignedId;
            myCfg.FirstRun = false;

            string hostIp = hostEndpoint.Address.ToString();
            NeighborConfig? existing = myCfg.Neighbors.FirstOrDefault(
                n => n.Host.Trim() == hostIp || n.MachineId == grant.HostId || n.Name == grant.HostName);
            if (existing != null)
            {
                // Re-pair (e.g. after a key rotation): update in place.
                existing.MachineId = grant.HostId;
                existing.Name = grant.HostName;
                existing.Host = hostIp;
                existing.Port = (uint)grant.Port;
            }
            else if (grant.GridX != null && grant.GridY != null)
            {
                // The host told us which cell it placed us at (host-relative).
                // From here the host sits at the NEGATED cell — this is what
                // makes both machines agree on geometry. (v2.0.0 had each
                // side pick its own first-free side, which could disagree.)
                myCfg.Neighbors.Add(new NeighborConfig
                {
                    GridX = -grant.GridX.Value,
                    GridY = -grant.GridY.Value,
                    MachineId = grant.HostId,
                    Host = hostIp,
                    Name = grant.HostName,
                    Port = (uint)grant.Port,
                });
            }
            else
            {
                // Legacy host (pre-grid build): fall back to first-free-cell.
                var used = new HashSet<(int, int)>(
                    myCfg.Neighbors.Where(n => n.IsConfigured).Select(n => (n.GridX, n.GridY)));
                (int, int)[] order = { (-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (1, -1), (-1, 1), (1, 1) };
                (int, int)? free = null;
                foreach ((int x, int y) in order)
                    if (!used.Contains((x, y))) { free = (x, y); break; }
                if (free == null)
                    return (false, "this machine's matrix is full — remove a neighbor, then re-join", null);
                myCfg.Neighbors.Add(new NeighborConfig
                {
                    GridX = free.Value.Item1,
                    GridY = free.Value.Item2,
                    MachineId = grant.HostId,
                    Host = hostIp,
                    Name = grant.HostName,
                    Port = (uint)grant.Port,
                });
            }

            return (true,
                $"Joined {grant.HostName} as machine {grant.AssignedId}" +
                (grant.Rotated ? " (new key installed)" : ""),
                grant);
        }
        catch (FormatException) { return (false, "invalid host key material", null); }
        catch (CryptographicException ex) { return (false, $"crypto failure: {ex.Message}", null); }
        catch (SocketException ex) { return (false, $"network failure: {ex.Message}", null); }
        catch (Exception ex) { return (false, $"unexpected: {ex.Message}", null); }
    }

    private static void SendJson(UdpClient udp, IPEndPoint to, PairMessage msg)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(msg, JsonOpts);
        udp.Send(bytes, bytes.Length, to);
    }

    /// <summary>Shared probe parse for the resident ProbeWatcher (v2.6):
    /// same JSON options as the pairing window; returns the message only for
    /// version-matching "probe" traffic, null for everything else.</summary>
    internal static PairMessage? TryParseProbe(byte[] data)
    {
        try
        {
            PairMessage? msg = JsonSerializer.Deserialize<PairMessage>(data, JsonOpts);
            if (msg == null || msg.V != MessageVersion || msg.T != "probe") return null;
            return msg;
        }
        catch { return null; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public void Dispose()
    {
        Stop();
        try { _udp?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
    }
}

/// <summary>A discovered pairing window (joiner side).</summary>
public sealed class PairOffer
{
    public string PairId = "";
    public string Name = "";
    public uint HostId;
    public int Port = AppConfig.DefaultPort;
    public int ProtocolVer;
    public string WindowEndsRaw = "";
    public bool RotatesKey;
    public IPEndPoint Endpoint = new(IPAddress.Loopback, PairingManager.UdpPort);

    public override string ToString() => $"{Name} (machine {HostId}) — {(RotatesKey ? "rotates key" : "shares key")}";
}

/// <summary>The decrypted grant payload: everything a joiner needs.</summary>
public sealed class JoinGrant
{
    public string Key { get; set; } = "";
    public uint HostId { get; set; }
    public string HostName { get; set; } = "";
    public int Port { get; set; } = AppConfig.DefaultPort;
    public uint AssignedId { get; set; }
    public bool Rotated { get; set; }
    /// <summary>Host-assigned grid cell (HOST-relative) for the joiner. The
    /// joiner stores the host at the negated cell. Null = legacy host
    /// (pre-grid build); the joiner then falls back to first-free-cell.</summary>
    public int? GridX { get; set; }
    public int? GridY { get; set; }
}

/// <summary>One joiner the host saw (UI list + self-test observability).</summary>
public sealed class PairingJoinRequest
{
    public string Name = "";
    public string Endpoint = "";
    public uint AssignedId;
    public bool Approved;
    public string Error = "";
    public DateTime ReceivedUtc = DateTime.UtcNow;
}

/// <summary>Uniform JSON message for all pairing traffic (offer/probe/join/grant/deny).</summary>
public sealed class PairMessage
{
    public int V { get; set; } = PairingManager.MessageVersion;
    public string T { get; set; } = "";
    public string? PairId { get; set; }
    public string? Name { get; set; }
    public int? HostId { get; set; }
    public int? Port { get; set; }
    public int? Ver { get; set; }
    public string? WindowEnds { get; set; }
    public bool? Rotate { get; set; }
    public int? CurId { get; set; }
    public string? Pub { get; set; }
    public string? Nonce { get; set; }
    public int? MyPort { get; set; }
    public long? Ts { get; set; }
    public string? HostPub { get; set; }
    public string? Wrap { get; set; }
    public string? Reason { get; set; }
}

internal sealed class PairingException : Exception
{
    public PairingException(string message) : base(message) { }
}

/// <summary>
/// Pairing crypto (stateless, unit-testable): ephemeral ECDH P-256 ->
/// HKDF-SHA256(salt=pairId, info="OpenBorders.pairing.v2") -> AES-256-GCM
/// with the joiner's nonce bound into the AAD. No long-lived secrets on the
/// wire; every grant uses a fresh host ephemeral key.
/// </summary>
public static class PairingCrypto
{
    public const string HkdfInfo = "OpenBorders.pairing.v2";
    public const int NonceSize = 12;
    public const int TagSize = 16;

    public static ECDiffieHellman NewEphemeral() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>Export as the uncompressed point 0x04 || X(32) || Y(32).</summary>
    public static byte[] ExportPublic(ECDiffieHellman ex)
    {
        ECParameters p = ex.ExportParameters(false);
        byte[] q = new byte[65];
        q[0] = 0x04;
        p.Q.X!.CopyTo(q, 1);
        p.Q.Y!.CopyTo(q, 33);
        return q;
    }

    public static ECDiffieHellman ImportPublic(byte[] q)
    {
        if (q.Length != 65 || q[0] != 0x04) throw new CryptographicException("bad public key");
        ECParameters p = new()
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = q[1..33], Y = q[33..65] },
        };
        return ECDiffieHellman.Create(p);
    }

    /// <summary>ECDH secret -> HKDF-SHA256 with the pairId as salt. Both
    /// sides derive the same 32-byte wrap key; the pairId binds it to one
    /// pairing session (a stale scan from another window cannot unwrap).</summary>
    public static byte[] DeriveWrapKey(ECDiffieHellman mine, byte[] otherPublic, string pairId)
    {
        using ECDiffieHellman other = ImportPublic(otherPublic);
        byte[] ikm = mine.DeriveKeyFromHash(other.PublicKey, HashAlgorithmName.SHA256);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32,
            salt: Encoding.UTF8.GetBytes(pairId),
            info: Encoding.UTF8.GetBytes(HkdfInfo));
    }

    /// <summary>AES-256-GCM. Output = nonce(12) || ciphertext || tag(16).</summary>
    public static byte[] Wrap(byte[] wrapKey, byte[] aad, byte[] plaintext)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] ct = new byte[plaintext.Length];
        byte[] tag = new byte[TagSize];
        using AesGcm aes = new(wrapKey, TagSize);
        aes.Encrypt(nonce, plaintext, ct, tag, aad);
        byte[] outBuf = new byte[NonceSize + ct.Length + TagSize];
        nonce.CopyTo(outBuf, 0);
        ct.CopyTo(outBuf, NonceSize);
        tag.CopyTo(outBuf, NonceSize + ct.Length);
        return outBuf;
    }

    /// <summary>Returns plaintext, or null when the tag/AAD does not verify
    /// (wrong key, wrong pairId, wrong nonce, or tampering).</summary>
    public static byte[]? Unwrap(byte[] wrapKey, byte[] aad, byte[] wrapped)
    {
        if (wrapped.Length < NonceSize + TagSize) return null;
        ReadOnlySpan<byte> nonce = wrapped.AsSpan(0, NonceSize);
        int ctLen = wrapped.Length - NonceSize - TagSize;
        byte[] pt = new byte[ctLen];
        try
        {
            using AesGcm aes = new(wrapKey, TagSize);
            aes.Decrypt(nonce, wrapped.AsSpan(NonceSize, ctLen), wrapped.AsSpan(NonceSize + ctLen, TagSize), pt, aad);
            return pt;
        }
        catch (CryptographicException) { return null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>AAD binding: pairId + joiner nonce (replay/session binding).</summary>
    public static byte[] AadFor(string pairId, string nonceB64) =>
        Encoding.UTF8.GetBytes(pairId + "|" + nonceB64);
}