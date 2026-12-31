using System.Net;
using System.Net.Sockets;
using OpenBorders.Core;
using OpenBorders.Protocol;

namespace OpenBorders.Net;

public enum LinkState
{
    NotConfigured,
    Connecting,
    Connected,
    Failed,
}

public sealed class NeighborStatus
{
    public NeighborConfig Config = new();
    public LinkState State = LinkState.NotConfigured;
    public string Detail = "";
    public DateTime LastChangeUtc = DateTime.UtcNow;
}

/// <summary>
/// The mesh: owns the listening socket, one PeerLink per configured neighbor,
/// heartbeats, dead-peer detection, reconnect backoff, and packet routing.
///
/// Topology note: every machine connects to every other machine it shares a
/// grid with (full mesh within the grid), same as the original MWB. Input
/// packets carry a destination machine id, so routing is trivial: deliver if
/// des == me or des == ALL.
/// </summary>
public sealed class Mesh : IDisposable
{
    private readonly AppConfig _cfg;
    private readonly CryptoSession _crypto;
    private readonly object _lock = new();
    private readonly Dictionary<uint, PeerLink> _links = new();          // by peer machine id
    private readonly Dictionary<uint, NeighborStatus> _statuses = new(); // by neighbor config id
    private readonly Dictionary<uint, int> _reconnectAttempts = new();
    private readonly HashSet<uint> _dialing = new();
    private TcpListener? _listener;
    private Thread? _acceptThread;
    private System.Threading.Timer? _heartbeatTimer;
    private volatile bool _running;
    private readonly DateTime _startUtc = DateTime.UtcNow;

    public event Action<Packet>? PacketReceived;
    /// <summary>Raised whenever any neighbor's state changes (UI refresh).</summary>
    public event Action? StatusChanged;
    /// <summary>Raised when a neighbor link goes up/down (focus recovery etc.).</summary>
    public event Action<uint, bool, string>? NeighborChanged; // id, connected, detail

    public Mesh(AppConfig cfg)
    {
        _cfg = cfg;
        _crypto = new CryptoSession(CryptoSession.DeriveKey(cfg.Key));
        foreach (NeighborConfig n in cfg.Neighbors.Where(n => n.IsConfigured))
            _statuses[n.MachineId] = new NeighborStatus { Config = n };
    }

    public uint MyMachineId => _cfg.MachineId;
    public string MyName => _cfg.MachineName;

    public void Start()
    {
        _running = true;

        // Listener: the higher-id side of each pair accepts here.
        try
        {
            _listener = new TcpListener(IPAddress.Any, _cfg.Port);
            // Allow rebinding while connections from a previous run or a
            // mesh restart (key rotation) are still in TIME_WAIT — Windows
            // holds them ~2 min and the default exclusive bind would fail
            // the rebind (verified: .Server is settable pre-Start on .NET 10).
            _listener.Server.ExclusiveAddressUse = false;
            _listener.Start();
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "Mesh-accept" };
            _acceptThread.Start();
        }
        catch (SocketException ex)
        {
            AppConfigLog($"listener failed on port {_cfg.Port}: {ex.Message}");
            foreach (NeighborStatus s in _statuses.Values)
            {
                s.State = LinkState.Failed;
                s.Detail = $"cannot listen on port {_cfg.Port} ({ex.Message})";
            }
            StatusChanged?.Invoke();
            return;
        }

        // Outbound dials: we only dial neighbors with a HIGHER machine id
        // (the lower-id side of each pair always initiates — deterministic,
        // no duplicate links, no dedup race).
        foreach (NeighborStatus s in _statuses.Values)
        {
            if (s.Config.MachineId > _cfg.MachineId)
                _ = Task.Run(() => DialWithRetry(s));
        }

        _heartbeatTimer = new System.Threading.Timer(HeartbeatTick, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    private void AcceptLoop()
    {
        while (_running)
        {
            TcpClient tcp;
            try { tcp = _listener!.AcceptTcpClient(); }
            catch (Exception) { return; } // listener stopped

            tcp.NoDelay = true;
            PeerLink link;
            try
            {
                link = PeerLink.FromAccepted(tcp, _crypto, _cfg.MachineId, _cfg.MachineName);
            }
            catch (Exception ex)
            {
                AppConfigLog($"accept failed: {ex.Message}");
                try { tcp.Close(); } catch { }
                continue;
            }
            link.HandshakeCompleted += () => OnLinkReady(link, inbound: true);
            link.LinkFailed += reason => OnLinkFailed(link, reason);
            link.PacketReceived += p => Route(p);
        }
    }

    private void DialWithRetry(NeighborStatus status)
    {
        // Guard against two concurrent dialers for the same neighbor
        // (Start + a LinkFailed-triggered retry racing each other).
        lock (_lock)
        {
            if (!_dialing.Add(status.Config.MachineId)) return;
        }
        try
        {
            while (_running)
            {
                if (IsLinkAlive(status.Config.MachineId)) return; // already up (e.g. inbound won the race)

            int attempt = _reconnectAttempts.GetValueOrDefault(status.Config.MachineId, 0);
            SetStatus(status.Config.MachineId, LinkState.Connecting,
                $"connecting to {status.Config.Host} (attempt {attempt + 1})");

            PeerLink? link = PeerLink.Connect(
                status.Config.Host.Trim(),
                status.Config.Port != 0 ? (int)status.Config.Port : _cfg.Port,
                _crypto,
                _cfg.MachineId, _cfg.MachineName, status.Config.MachineId,
                TimeSpan.FromSeconds(5));

            if (link == null)
            {
                SetStatus(status.Config.MachineId, LinkState.Failed,
                    $"cannot reach {status.Config.Host}:{_cfg.Port}");
            }
            else
            {
                link.HandshakeCompleted += () => OnLinkReady(link, inbound: false);
                link.LinkFailed += reason => OnLinkFailed(link, reason);
                link.PacketReceived += p => Route(p);

                // Give the handshake up to 6s; failure paths (bad key, version,
                // identity mismatch) arrive via LinkFailed and re-enter this loop.
                for (int i = 0; i < 60 && !link.IsReady; i++) Thread.Sleep(100);

                if (link.IsReady)
                {
                    _reconnectAttempts.Remove(status.Config.MachineId);
                    return;
                }

                // Not ready and not failed: tear it down and retry.
                bool stillRegistered;
                lock (_lock) stillRegistered = _links.Values.Contains(link);
                if (stillRegistered) link.Dispose();
                SetStatus(status.Config.MachineId, LinkState.Failed,
                    $"handshake with {status.Config.Host} timed out");
            }

            if (!_running || IsLinkAlive(status.Config.MachineId)) return;
            int next = Math.Min(5, _reconnectAttempts.GetValueOrDefault(status.Config.MachineId, 0) + 1);
            _reconnectAttempts[status.Config.MachineId] = next;
            SleepBackoff(next);
            } // while
        }
        finally
        {
            lock (_lock) _dialing.Remove(status.Config.MachineId);
        }
    }

    private static void SleepBackoff(int attempt)
    {
        int seconds = Math.Min(30, 1 << Math.Min(attempt, 5)); // 2,4,8,16,30,30...
        Thread.Sleep(seconds * 1000);
    }

    private bool IsLinkAlive(uint peerMachineId)
    {
        lock (_lock)
            return _links.TryGetValue(peerMachineId, out PeerLink? l) && l != null && l.IsReady;
    }

    /// <summary>Live link for a peer machine id, or null. Brain-mode credential
    /// shares use RemoteEndpoint (ip:port) and PeerName; the Session uses it to
    /// address a peer's agent endpoint.</summary>
    public PeerLink? GetLink(uint peerMachineId)
    {
        lock (_lock)
            return _links.TryGetValue(peerMachineId, out PeerLink? l) ? l : null;
    }

    private void OnLinkReady(PeerLink link, bool inbound)
    {
        lock (_lock)
        {
            // Duplicate/conflict guard: one link per peer machine id. If we
            // already have a link to this id (e.g. both sides dialed because
            // ids were misconfigured equal, or a race), keep the existing one.
            if (_links.TryGetValue(link.PeerMachineId, out PeerLink? existing) && existing != null && !ReferenceEquals(existing, link))
            {
                AppConfigLog($"duplicate link to machine {link.PeerMachineId}; closing the new one");
                Task.Run(() => { try { link.Dispose(); } catch { } });
                return;
            }
            _links[link.PeerMachineId] = link;
        }
        _reconnectAttempts.Remove(link.PeerMachineId);
        SetStatusForPeer(link.PeerMachineId, LinkState.Connected, $"{link.PeerName} ({link.RemoteEndpoint})");
        NeighborChanged?.Invoke(link.PeerMachineId, true, link.PeerName);
    }

    private void OnLinkFailed(PeerLink link, string reason)
    {
        bool removed;
        lock (_lock) removed = _links.Remove(link.PeerMachineId);
        link.Dispose();
        if (!removed) return; // already superseded by a newer link

        SetStatusForPeer(link.PeerMachineId, LinkState.Failed, reason);
        NeighborChanged?.Invoke(link.PeerMachineId, false, reason);

        // If we own the dial side for this neighbor, keep retrying in the
        // background (DialWithRetry is idempotent: it bails if a link is up).
        NeighborStatus? status = _statuses.Values.FirstOrDefault(s => s.Config.MachineId == link.PeerMachineId);
        if (status != null && status.Config.MachineId > _cfg.MachineId && _running)
            _ = Task.Run(() => DialWithRetry(status));
    }

    private void Route(Packet p)
    {
        if (p.Des == _cfg.MachineId || p.Des == MachineIds.All)
            PacketReceived?.Invoke(p);
    }

    private void HeartbeatTick(object? state)
    {
        if (!_running) return;
        ulong uptime = (ulong)(DateTime.UtcNow - _startUtc).TotalMilliseconds;
        List<PeerLink> snapshot;
        lock (_lock) snapshot = _links.Values.ToList();

        foreach (PeerLink link in snapshot)
        {
            try
            {
                Packet hb = Packet.Create(PacketType.Heartbeat, _cfg.MachineId, MachineIds.All);
                hb.HelloMachineId = _cfg.MachineId;
                hb.UptimeMs = uptime;
                link.SendPacket(hb);
            }
            catch (Exception ex)
            {
                AppConfigLog($"heartbeat send failed to {link.PeerMachineId}: {ex.Message}");
            }

            // Dead-peer detection: no traffic for 8s => drop the link.
            if ((DateTime.UtcNow - link.LastRecvUtc).TotalSeconds > 8)
            {
                AppConfigLog($"peer {link.PeerMachineId} silent for >8s; dropping link");
                link.Dispose(); // receive loop ends -> LinkFailed -> reconnect path
            }
        }
    }

    /// <summary>Send to one machine. Returns false if no ready link exists.</summary>
    public bool SendTo(uint machineId, Packet p)
    {
        PeerLink? link;
        lock (_lock) _links.TryGetValue(machineId, out link);
        if (link == null || !link.IsReady) return false;
        try { link.SendPacket(p); return true; }
        catch (Exception ex)
        {
            AppConfigLog($"send to {machineId} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Send to every ready link (heartbeats, ALL-mode input, owner-changed broadcasts).</summary>
    public void SendToAll(Packet p)
    {
        List<PeerLink> snapshot;
        lock (_lock) snapshot = _links.Values.ToList();
        foreach (PeerLink link in snapshot)
        {
            try { link.SendPacket(p); }
            catch (Exception ex) { AppConfigLog($"broadcast send failed: {ex.Message}"); }
        }
    }

    public IReadOnlyList<NeighborStatus> GetStatuses()
    {
        lock (_lock) return _statuses.Values.ToList();
    }

    public int ReadyLinkCount
    {
        get { lock (_lock) return _links.Values.Count(l => l != null && l.IsReady); }
    }

    private void SetStatus(uint machineId, LinkState state, string detail)
    {
        if (!_statuses.TryGetValue(machineId, out NeighborStatus? s)) return;
        s.State = state;
        s.Detail = detail;
        s.LastChangeUtc = DateTime.UtcNow;
        StatusChanged?.Invoke();
    }

    private void SetStatusForPeer(uint peerMachineId, LinkState state, string detail)
    {
        // The peer's real machine id may differ from the configured one only
        // if config is wrong; match by configured id first, else by peer id.
        if (_statuses.ContainsKey(peerMachineId))
            SetStatus(peerMachineId, state, detail);
        else
        {
            NeighborStatus s = new()
            {
                Config = new NeighborConfig { MachineId = peerMachineId, Host = "?", Name = detail },
                State = state,
                Detail = detail,
            };
            lock (_lock) _statuses[peerMachineId] = s;
            StatusChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _heartbeatTimer?.Dispose(); } catch { }
        try { _listener?.Stop(); } catch { }
        List<PeerLink> snapshot;
        lock (_lock) snapshot = _links.Values.ToList();
        foreach (PeerLink l in snapshot)
        {
            try { l.Dispose(); } catch { }
        }
    }

    private static void AppConfigLog(string msg)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenBorders");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "openborders.log"),
                $"{DateTime.UtcNow:O} [mesh] {msg}{Environment.NewLine}");
        }
        catch { }
    }
}