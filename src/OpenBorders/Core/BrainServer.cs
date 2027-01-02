using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenBorders.Core;

/// <summary>
/// "Brain mode" (freefall variant): the grid orchestrator. Lives inside the
/// OpenBorders app on the main PC. An operator (Hermes, obctl-style clients,
/// scripts) talks to the brain; the brain routes actions to the linked
/// machines' agent endpoints. This is the freefall BRAIN role with the client
/// registry replaced by our mesh grid and the WebSocket protocol replaced by
/// our JSON-lines agent protocol - see docs/BRAIN_MODE.md for the mapping.
///
/// OFF by default, toggled in Setup ("Brain (freefall variant)" card).
/// Binds loopback by default (BrainBind) - the brain can drive the whole
/// grid, so LAN exposure is a deliberate choice. Every call, including auth
/// failures, is appended to brain-audit.log next to config.json; tokens are
/// masked and never logged. Fails closed on an empty configured token.
///
/// Wire protocol v1 (same shape as the agent protocol):
///   C-&gt;S: {"method":"auth","token":"..."}       (first line; failure closes)
///   S-&gt;C: {"ok":true,"brain":"ob-brain/1","variant":"freefall-mesh",...}
///          or {"ok":false,"error":"auth failed"}
///   C-&gt;S: {"id":N,"method":"m","args":{...}}
///   S-&gt;C: {"id":N,"ok":true,"result":{...}} or {"id":N,"ok":false,"error":"..."}
///
/// Methods v1: ping, status, machines, act, act_batch, release, finish.
///
/// Dry-run semantics (freefall's default mode, one level up): a call may carry
/// "live":true. Input-gated methods (click/move/scroll/type/key/drag/
/// mouse_*/open/update) are planned and returned - never routed - unless live is
/// true; a dry act_batch is fully planned with nothing routed. Everything
/// else (shell/clipboard/observation/release) routes immediately, matching
/// agent-mode posture. The target machine's own AgentDryRun gate stays as a
/// second lock: even a live-routed input call is refused there while the
/// target has Live control off.
///
/// Peer credentials arrive over the mesh link: when a peer has
/// AgentShareWithGrid on, it sends us an AgentCred packet (port + token) on
/// link-up; we keep them in memory only and drop them on link loss.
/// </summary>
public sealed class BrainServer : IDisposable
{
    public const string Version = "ob-brain/1";
    public const string Variant = "freefall-mesh";

    public event Action<string>? StatusMessage;

    /// <summary>Actual listening port (config 0 = ephemeral, used by tests).</summary>
    public int ListenPort { get; private set; }
    public bool Running { get; private set; }
    public string AuditPath { get; private set; } = "";

    /// <summary>Test hook (self-test): redirect the audit log away from the real one.</summary>
    internal string? AuditPathOverride;

    private const int MaxConns = 8;
    private const int MaxRequestLine = 64 * 1024;
    private const int IdleTimeoutMs = 120_000;
    private const int RouteTimeoutMs = 45_000;
    private const int MaxBatchSteps = 8;      // freefall act_batch parity
    private const int MaxSessionLog = 500;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>One routable target: a machine whose agent endpoint we can reach.</summary>
    internal sealed record PeerTarget(uint Id, string Name, string Ip, int Port, string Token, bool Self);

    private sealed record RouteOutcome(bool Ok, string Error, JsonNode? Result, long Ms);

    /// <summary>Standalone fallback store (self-test brains without a Session).
    /// Production brains read the Session's _peerCreds, fed by AgentCred shares
    /// over the mesh link (in-memory; re-shared on every link-up).</summary>
    private readonly ConcurrentDictionary<uint, Session.PeerCred> _localPeers = new();

    private readonly Session? _session;   // null for standalone/self-test brains
    private readonly AppConfig _cfg;
    private readonly DateTime _startUtc = DateTime.UtcNow;
    private TcpListener? _listener;
    private readonly object _auditLock = new();
    private readonly object _connsLock = new();
    private readonly List<Thread> _connThreads = new();
    private readonly List<TcpClient> _liveConns = new();

    // Session activity log for `finish` (bounded).
    private readonly object _logLock = new();
    private readonly List<string> _sessionLog = new();
    private int _actionsTotal, _actionsOk, _actionsDry;

    public BrainServer(AppConfig cfg, Session? session = null)
    {
        _cfg = cfg;
        _session = session;
    }

    // ------------------------------------------------------------------
    // Peer credential store (Session pushes; self-test sets directly)
    // ------------------------------------------------------------------

    internal void SetPeerAgent(uint id, string name, string ip, int port, string token)
    {
        if (id == 0 || port <= 0 || string.IsNullOrEmpty(token)) return;
        _localPeers[id] = new Session.PeerCred(name, ip, port, token);
    }

    internal void RemovePeerAgent(uint id) => _localPeers.TryRemove(id, out _);

    /// <summary>Peer credential entries: the Session's live store in production,
    /// the local fallback for standalone/test brains.</summary>
    private IEnumerable<(uint Id, Session.PeerCred Cred)> PeerEntries
    {
        get
        {
            if (_session != null)
            {
                foreach (KeyValuePair<uint, Session.PeerCred> kv in _session._peerCreds)
                    yield return (kv.Key, kv.Value);
            }
            else
            {
                foreach (KeyValuePair<uint, Session.PeerCred> kv in _localPeers)
                    yield return (kv.Key, kv.Value);
            }
        }
    }

    // ------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------

    public void Start()
    {
        if (Running) return;
        // Auth gate: with BrainAuthEnabled the endpoint fails closed on an empty
        // token (an empty token would authenticate everyone). With auth OFF the
        // endpoint is deliberately open (loopback-bound) and needs no token.
        if (_cfg.BrainAuthEnabled && string.IsNullOrEmpty(_cfg.BrainToken))
        {
            StatusMessage?.Invoke("brain mode: no token configured - endpoint not started");
            return;
        }
        if (!_cfg.BrainAuthEnabled)
            StatusMessage?.Invoke("brain mode: auth DISABLED - open access (no token required)");
        // Empty/invalid bind => loopback. The brain can drive the whole grid;
        // LAN exposure must be deliberate (BrainBind = a specific local IP).
        if (!IPAddress.TryParse(_cfg.BrainBind, out IPAddress? bind)) bind = IPAddress.Loopback;
        _listener = new TcpListener(bind, _cfg.BrainPort <= 0 ? 0 : _cfg.BrainPort);
        _listener.Start();
        ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        string dir = Path.GetDirectoryName(AppConfig.ConfigPath) ?? ".";
        AuditPath = AuditPathOverride ?? Path.Combine(dir, "brain-audit.log");
        Running = true;
        Thread accept = new(AcceptLoop) { IsBackground = true, Name = "ob-brain-accept" };
        lock (_connsLock) _connThreads.Add(accept);
        accept.Start();
        StatusMessage?.Invoke($"brain listening on {bind}:{ListenPort} (variant {Variant})");
    }

    public void Dispose()
    {
        Running = false;
        try { _listener?.Stop(); } catch { }
        _listener = null;
        lock (_connsLock)
        {
            foreach (TcpClient c in _liveConns.ToList()) { try { c.Close(); } catch { } }
            _liveConns.Clear();
        }
    }

    private void AcceptLoop()
    {
        while (Running)
        {
            TcpClient conn;
            try { conn = _listener!.AcceptTcpClient(); }
            catch { break; } // listener stopped

            lock (_connsLock)
            {
                _connThreads.RemoveAll(t => !t.IsAlive);
                if (_liveConns.Count >= MaxConns)
                {
                    try
                    {
                        conn.Client.Send(Encoding.UTF8.GetBytes(
                            "{\"ok\":false,\"error\":\"too many connections\"}\n"));
                        conn.Close();
                    }
                    catch { }
                    continue;
                }
            }

            Thread t = new(() => HandleConnection(conn)) { IsBackground = true, Name = "ob-brain-conn" };
            lock (_connsLock) _connThreads.Add(t);
            t.Start();
        }
    }

    // ------------------------------------------------------------------
    // Connection handling (mirrors AgentServer's wire shape)
    // ------------------------------------------------------------------

    private void HandleConnection(TcpClient conn)
    {
        lock (_connsLock) _liveConns.Add(conn);
        try
        {
            using (conn)
            {
                conn.NoDelay = true;
                conn.ReceiveTimeout = IdleTimeoutMs;
                NetworkStream stream = conn.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, false, MaxRequestLine, leaveOpen: true);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true)
                { AutoFlush = true };

                // First line must be auth; everything after is calls. When
                // BrainAuthEnabled is off the endpoint is open: consume the first
                // line (obctl and every client sends an auth line) WITHOUT
                // validating a token, then proceed.
                string? first = reader.ReadLine();
                if (first == null || !Running) return;

                if (_cfg.BrainAuthEnabled)
                {
                    string token = "";
                    try { token = JsonNode.Parse(first)?["token"]?.GetValue<string>() ?? ""; }
                    catch { }

                    byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(token));
                    byte[] b = SHA256.HashData(Encoding.UTF8.GetBytes(_cfg.BrainToken));
                    if (!CryptographicOperations.FixedTimeEquals(a, b))
                    {
                        Audit(conn, "auth", "", false, "auth failed", 0);
                        writer.WriteLine("{\"ok\":false,\"error\":\"auth failed\"}");
                        return;
                    }
                    Audit(conn, "auth", "", true, "", 0);
                }
                else
                {
                    Audit(conn, "auth", "", true, "open (brain auth disabled)", 0);
                }

                writer.WriteLine(JsonSerializer.Serialize(new JsonObject
                {
                    ["ok"] = true,
                    ["brain"] = Version,
                    ["variant"] = Variant,
                    ["machine"] = _cfg.MachineName,
                    ["machine_id"] = _cfg.MachineId,
                    ["protocol"] = 1,
                    ["audit"] = Path.GetFileName(AuditPath),
                }, JsonOpts));

                while (Running)
                {
                    string? line = reader.ReadLine();
                    if (line == null) break; // peer closed
                    if (line.Length == 0) continue;

                    int id = 0;
                    string method = "";
                    JsonNode? args = null;
                    string? parseError = null;
                    try
                    {
                        JsonNode? req = JsonNode.Parse(line);
                        id = req?["id"]?.GetValue<int>() ?? 0;
                        method = req?["method"]?.GetValue<string>() ?? "";
                        args = req?["args"];
                    }
                    catch (Exception ex) { parseError = "bad request json: " + ex.Message; }

                    if (parseError != null)
                    {
                        Audit(conn, method.Length > 0 ? method : "?", "", false, parseError, 0);
                        WriteError(writer, id, parseError);
                        continue;
                    }

                    DateTime t0 = DateTime.UtcNow;
                    try
                    {
                        object? result = BrainDispatch(conn, method, args, out string? error);
                        long ms = (long)(DateTime.UtcNow - t0).TotalMilliseconds;
                        // "" counts as no-error: TryResolveMachine leaves it "" on success.
                        bool ok = string.IsNullOrEmpty(error);
                        Audit(conn, method, Summarize(args), ok, error ?? "", ms);
                        if (!ok) WriteError(writer, id, error!);
                        else WriteResult(writer, id, result);
                    }
                    catch (Exception ex)
                    {
                        long ms = (long)(DateTime.UtcNow - t0).TotalMilliseconds;
                        Audit(conn, method, Summarize(args), false, ex.Message, ms);
                        WriteError(writer, id, method + " failed: " + ex.Message);
                    }
                }
            }
        }
        catch (IOException) { /* peer vanished or idle timeout - normal */ }
        catch (SocketException) { }
        catch (Exception ex)
        {
            Audit(conn, "conn", "", false, ex.Message, 0);
        }
        finally
        {
            lock (_connsLock) _liveConns.Remove(conn);
        }
    }

    // ------------------------------------------------------------------
    // Brain dispatch
    // ------------------------------------------------------------------

    private object? BrainDispatch(TcpClient conn, string method, JsonNode? args, out string? error)
    {
        error = null;
        switch (method)
        {
            case "ping":
                return new
                {
                    pong = true,
                    brain = Version,
                    variant = Variant,
                    machine = _cfg.MachineName,
                    machine_id = _cfg.MachineId,
                    uptime_s = (int)(DateTime.UtcNow - _startUtc).TotalSeconds,
                };

            case "status":
                return new
                {
                    brain = Version,
                    variant = Variant,
                    machine = _cfg.MachineName,
                    machine_id = _cfg.MachineId,
                    uptime_s = (int)(DateTime.UtcNow - _startUtc).TotalSeconds,
                    dry_run_default = true,
                    agent_share_with_grid = _cfg.AgentShareWithGrid,
                    self_agent = new
                    {
                        enabled = _cfg.AgentModeEnabled,
                        port = _cfg.AgentPort,
                        has_token = !string.IsNullOrEmpty(_cfg.AgentToken),
                    },
                    // Never includes peer tokens - only addressing info.
                    peers = PeerEntries
                        .Select(kv => new { id = kv.Id, name = kv.Cred.Name, ip = kv.Cred.Ip, port = kv.Cred.Port })
                        .OrderBy(p => p.id).ToList<object>(),
                };

            case "machines":
                {
                    // v2.6: merge the swarm roster so the brain shows EVERY
                    // machine in the unified grid - not just those sharing
                    // agent credentials. Roster-only entries: agent_ready=false.
                    var rows = new List<(uint Id, object Row)>();
                    var seen = new HashSet<uint>();
                    foreach ((uint pid, Session.PeerCred c) in PeerEntries)
                    {
                        seen.Add(pid);
                        rows.Add((pid, new { id = pid, name = c.Name, ip = c.Ip, port = c.Port, agent_ready = true }));
                    }
                    if (_session != null)
                        foreach (SwarmMember m in _session.SwarmRoster)
                            if (!seen.Contains(m.Id) && m.Id != _cfg.MachineId)
                            {
                                seen.Add(m.Id);
                                rows.Add((m.Id, new { id = m.Id, name = m.Name, ip = m.Ip, port = m.Port, agent_ready = false }));
                            }
                    return new
                    {
                        self = new
                        {
                            id = _cfg.MachineId,
                            name = _cfg.MachineName,
                            agent_ready = _cfg.AgentModeEnabled
                                          && !string.IsNullOrEmpty(_cfg.AgentToken)
                                          && _cfg.AgentPort > 0,
                        },
                        peers = rows.OrderBy(r => r.Id).Select(r => r.Row).ToList<object>(),
                        swarm_master_id = (long)(_cfg.BrainModeEnabled ? _cfg.MachineId : (_session?.SwarmMasterId ?? 0)),
                        layout_sync = _cfg.SwarmLayoutSync,
                    };
                }

            case "act":
                return Act(conn, args, out error);

            case "act_batch":
                return ActBatch(conn, args, out error);

            case "release":
            {
                // Panic brake: always routed, never gated (agent-mode parity).
                if (!TryResolveMachine(args, out PeerTarget t, out error)) return new { };
                RouteOutcome ro = RouteRaw(t, "release_input", null, 0);
                LogRoute(conn, t, "release_input", null, ro);
                if (!ro.Ok) { error = ro.Error; return new { }; }
                return new { machine = t.Id, machine_name = t.Name, released = true };
            }

            case "finish":
            {
                lock (_logLock)
                {
                    List<string> recent = _sessionLog.Skip(Math.Max(0, _sessionLog.Count - 8)).ToList();
                    Audit(conn, "finish", "", true, "", 0);
                    return new
                    {
                        summary = new
                        {
                            actions = _actionsTotal,
                            ok = _actionsOk,
                            dry_planned = _actionsDry,
                            started_utc = _startUtc.ToString("s"),
                            recent,
                        },
                    };
                }
            }

            default:
                error = "unknown brain method: " + method;
                return null;
        }
    }

    /// <summary>Destructive/input methods: planned-only under dry-run unless
    /// the call carries live:true (update = hot rollover - it stops the
    /// target). Everything else routes immediately (agent-mode posture:
    /// shell/clipboard/observation are data-side).</summary>
    private static bool IsGated(string method) =>
        method is "click" or "move" or "scroll" or "type" or "key"
                 or "drag" or "mouse_down" or "mouse_up" or "open" or "update";

    private object Act(TcpClient conn, JsonNode? args, out string? error)
    {
        error = null;
        if (!TryResolveMachine(args, out PeerTarget t, out error)) return new { };
        string method = "";
        try { method = args?["method"]?.GetValue<string>() ?? ""; } catch { }
        if (method.Length == 0) { error = "method is required"; return new { }; }
        bool live = GetBool(args, "live", false);
        JsonNode? stepArgs = args?["args"];

        if (IsGated(method) && !live)
        {
            lock (_logLock)
            {
                _actionsTotal++; _actionsDry++;
                _sessionLog.Add(Now() + $" | DRY  | m{t.Id} {method}");
                TrimLog();
            }
            return new
            {
                dry_run = true,
                machine = t.Id,
                machine_name = t.Name,
                method,
                args = stepArgs?.ToJsonString(),
                note = "brain dry-run default (freefall): input-gated action planned, NOT routed. "
                     + "Set live:true to route it; the target's own Live control gate still applies.",
            };
        }

        RouteOutcome ro = RouteRaw(t, method, stepArgs, 0);
        LogRoute(conn, t, method, stepArgs, ro);
        return new
        {
            machine = t.Id,
            machine_name = t.Name,
            method,
            routed = true,
            ok = ro.Ok,
            error = ro.Ok ? null : ro.Error,
            result = ro.Ok ? ro.Result : null,
            ms = ro.Ms,
        };
    }

    private object ActBatch(TcpClient conn, JsonNode? args, out string? error)
    {
        error = null;
        if (args?["steps"] is not JsonArray steps) { error = "steps array is required"; return new { }; }
        if (steps.Count == 0) { error = "steps must not be empty"; return new { }; }
        if (steps.Count > MaxBatchSteps) { error = $"max {MaxBatchSteps} steps per batch (freefall act_batch parity)"; return new { }; }
        string? rationale = GetStr(args, "rationale");
        bool live = GetBool(args, "live", false);

        // Validate + resolve every step first (fail fast - freefall planning).
        var resolved = new List<(PeerTarget T, string Method, JsonNode? Args)>();
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step) { error = $"step {i} must be an object"; return new { }; }
            string m = "";
            try { m = step["method"]?.GetValue<string>() ?? ""; } catch { }
            if (m.Length == 0) { error = $"step {i}: method is required"; return new { }; }
            if (!TryResolveMachine(step, out PeerTarget t, out string rerr))
            { error = $"step {i}: {rerr}"; return new { }; }
            resolved.Add((t, m, step["args"]));
        }

        // Dry batch = fully planned, NOTHING routed (the batch is the plan
        // unit; a single live `act` keeps agent-mode parity for non-gated
        // methods - documented in BRAIN_MODE.md).
        if (!live)
        {
            var plan = new List<object>();
            for (int i = 0; i < resolved.Count; i++)
            {
                var (t, m, sa) = resolved[i];
                plan.Add(new
                {
                    index = i,
                    machine = t.Id,
                    machine_name = t.Name,
                    method = m,
                    gated = IsGated(m),
                    args = sa?.ToJsonString(),
                });
            }
            lock (_logLock)
            {
                _actionsTotal++; _actionsDry++;
                _sessionLog.Add(Now() + $" | DRY  | batch x{resolved.Count}");
                TrimLog();
            }
            return new
            {
                dry_run = true,
                rationale,
                planned = plan.Count,
                plan,
                note = "brain dry-run default: batch fully planned, nothing routed. Set live:true to execute.",
            };
        }

        // Live batch: ordered execution, early stop on the first failed step
        // (freefall semantics); per-step results always come back.
        var results = new List<object>();
        string? stopNote = null;
        for (int i = 0; i < resolved.Count; i++)
        {
            var (t, m, sa) = resolved[i];
            RouteOutcome ro = RouteRaw(t, m, sa, i);
            LogRoute(conn, t, m, sa, ro);
            results.Add(new
            {
                index = i,
                machine = t.Id,
                machine_name = t.Name,
                method = m,
                ok = ro.Ok,
                result = ro.Ok ? ro.Result : null,
                error = ro.Ok ? null : ro.Error,
                ms = ro.Ms,
            });
            if (!ro.Ok) { stopNote = $"step {i} failed: {ro.Error}"; break; }
        }
        return new
        {
            rationale,
            live = true,
            executed = results.Count,
            total = resolved.Count,
            results,
            stop_note = stopNote,
        };
    }

    // ------------------------------------------------------------------
    // Machine resolution + routing
    // ------------------------------------------------------------------

    private bool TryResolveMachine(JsonNode? args, out PeerTarget target, out string error)
    {
        target = new PeerTarget(0, "", "", 0, "", false);
        error = "";
        JsonNode? m = args?["machine"];
        if (m == null) { error = "machine is required (id, name, or \"self\")"; return false; }

        uint id = 0;
        string? name = null;
        bool byName = false;
        try
        {
            if (m.GetValueKind() == JsonValueKind.Number) id = m.GetValue<uint>();
            else { name = m.GetValue<string>(); byName = true; }
        }
        catch { error = "machine must be a number or a string"; return false; }

        bool selfByName = byName &&
            (string.Equals(name, "self", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(name, "main", StringComparison.OrdinalIgnoreCase) ||
             (!string.IsNullOrEmpty(_cfg.MachineName) &&
              string.Equals(name, _cfg.MachineName, StringComparison.OrdinalIgnoreCase)));
        if ((!byName && id == _cfg.MachineId) || selfByName)
        {
            if (!SelfAgentAvailable(out error)) return false;
            target = SelfTarget();
            return true;
        }

        foreach ((uint pid, Session.PeerCred c) in PeerEntries)
        {
            if ((!byName && pid == id) ||
                (byName && !string.IsNullOrEmpty(c.Name) &&
                 string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            { target = new PeerTarget(pid, c.Name, c.Ip, c.Port, c.Token, false); return true; }
        }

        // v2.6.27: open-grid fallback. When this machine's agent auth is
        // disabled, every swarm member runs an open agent - route to it from
        // the roster address + default agent port even without a stored
        // credential (there is nothing to authenticate against). Persisted
        // static/shared creds remain the primary path; this only covers the
        // window before a peer's first share lands.
        if (!_cfg.AgentAuthEnabled && _session != null)
        {
            foreach (SwarmMember sm in _session.SwarmRoster)
            {
                if (sm.Id == _cfg.MachineId || string.IsNullOrEmpty(sm.Ip)) continue;
                bool match = !byName
                    ? sm.Id == id
                    : (!string.IsNullOrEmpty(sm.Name) &&
                       string.Equals(sm.Name, name, StringComparison.OrdinalIgnoreCase));
                if (!match) continue;
                int agentPort = _cfg.AgentPort > 0 ? _cfg.AgentPort : 15411;
                target = new PeerTarget(sm.Id, sm.Name, sm.Ip, agentPort, "", false);
                return true;
            }
        }

        error = byName
            ? $"machine '{name}' is not a known peer with agent credentials (check brain status)"
            : $"machine {id} is not a known peer with agent credentials (check brain status)";
        return false;
    }

    private bool SelfAgentAvailable(out string error)
    {
        error = "";
        if (!_cfg.AgentModeEnabled)
        { error = "this PC's agent endpoint is off - enable Agent mode in Setup for the brain to drive itself"; return false; }
        // v2.6.27: an empty token is fine in open mode (agent auth disabled).
        if (string.IsNullOrEmpty(_cfg.AgentToken) && _cfg.AgentAuthEnabled)
        { error = "this PC's agent token is empty - enable Agent mode in Setup to generate one"; return false; }
        if (_cfg.AgentPort <= 0)
        { error = "this PC's agent port is not set"; return false; }
        return true;
    }

    private PeerTarget SelfTarget()
    {
        string ip = "127.0.0.1";
        if (IPAddress.TryParse(_cfg.AgentBind, out IPAddress? ba) && ba != null) ip = ba.ToString();
        return new PeerTarget(_cfg.MachineId, _cfg.MachineName, ip, _cfg.AgentPort, _cfg.AgentToken, true);
    }

    /// <summary>Route one agent call to a peer endpoint: connect, auth with the
    /// peer token, send the call, return the peer's envelope. Transport
    /// failures become Ok:false (never thrown). The peer token is used but
    /// never logged.</summary>
    private static RouteOutcome RouteRaw(PeerTarget t, string method, JsonNode? stepArgs, int seed)
    {
        DateTime t0 = DateTime.UtcNow;
        static RouteOutcome Fail(string err, DateTime t0) =>
            new(false, err, null, (long)(DateTime.UtcNow - t0).TotalMilliseconds);
        try
        {
            using TcpClient peer = new();
            peer.ConnectAsync(t.Ip, t.Port).Wait(RouteTimeoutMs);
            peer.ReceiveTimeout = RouteTimeoutMs;
            peer.SendTimeout = RouteTimeoutMs;
            NetworkStream ns = peer.GetStream();
            using var rd = new StreamReader(ns, Encoding.UTF8, false, MaxRequestLine, leaveOpen: true);
            using var wr = new StreamWriter(ns, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

            wr.WriteLine(JsonSerializer.Serialize(new JsonObject
            {
                ["method"] = "auth",
                ["token"] = t.Token,
            }, JsonOpts));
            string? aline = rd.ReadLine();
            JsonNode? aresp = aline == null ? null : JsonNode.Parse(aline);
            bool aok = false;
            try { aok = aresp?["ok"]?.GetValue<bool>() ?? false; } catch { }
            if (!aok) return Fail("peer agent refused auth (token mismatch?)", t0);

            wr.WriteLine(JsonSerializer.Serialize(new JsonObject
            {
                ["id"] = seed,
                ["method"] = method,
                // DeepClone: the request's node already has a parent; a JsonNode
                // cannot be re-parented ("The node already has a parent.").
                ["args"] = stepArgs == null ? null : stepArgs.DeepClone(),
            }, JsonOpts));
            string? line = rd.ReadLine();
            if (line == null) return Fail("peer agent closed the connection", t0);
            JsonNode? resp = JsonNode.Parse(line);
            bool ok = false;
            try { ok = resp?["ok"]?.GetValue<bool>() ?? false; } catch { }
            if (!ok)
            {
                string e = "peer error";
                try { e = resp?["error"]?.GetValue<string>() ?? e; } catch { }
                return Fail(e, t0);
            }
            JsonNode? result = resp?["result"];
            return new RouteOutcome(true, "", result, (long)(DateTime.UtcNow - t0).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            string msg = ex is TimeoutException ? "route timed out" : ex.Message;
            if (ex is AggregateException agg && agg.InnerException != null)
                msg = agg.InnerException.Message;
            return Fail(msg, t0);
        }
    }

    private void LogRoute(TcpClient conn, PeerTarget t, string method, JsonNode? stepArgs, RouteOutcome ro)
    {
        lock (_logLock)
        {
            _actionsTotal++;
            if (ro.Ok) _actionsOk++;
            _sessionLog.Add(Now() + $" | m{t.Id} {method} -> " + (ro.Ok ? "ok" : "ERR " + ro.Error));
            TrimLog();
        }
        Audit(conn, $"route[{t.Id}].{method}", Summarize(stepArgs), ro.Ok, ro.Error, ro.Ms);
    }

    // ------------------------------------------------------------------
    // Helpers (mirror AgentServer's patterns)
    // ------------------------------------------------------------------

    private static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");

    private void TrimLog()
    {
        if (_sessionLog.Count > MaxSessionLog)
            _sessionLog.RemoveRange(0, _sessionLog.Count - MaxSessionLog);
    }

    private static int GetInt(JsonNode? args, string name, int def)
    {
        try { return args?[name]?.GetValue<int>() ?? def; } catch { return def; }
    }

    private static string? GetStr(JsonNode? args, string name)
    {
        try { return args?[name]?.GetValue<string>(); } catch { return null; }
    }

    private static bool GetBool(JsonNode? args, string name, bool def)
    {
        try { return args?[name]?.GetValue<bool>() ?? def; } catch { return def; }
    }

    private static string Summarize(JsonNode? args)
    {
        if (args == null) return "";
        try { return args.ToJsonString(); } catch { return "?"; }
    }

    private void Audit(TcpClient conn, string method, string argsJson, bool ok, string error, long ms)
    {
        string remote = "?";
        try { remote = conn.Client.RemoteEndPoint?.ToString() ?? "?"; } catch { }
        string line = string.Join(" | ",
            Now(),
            remote,
            method,
            MaskArgs(argsJson),
            ok ? "ok" : "ERR " + error,
            ms + "ms");
        try
        {
            lock (_auditLock)
                File.AppendAllText(AuditPath, line + Environment.NewLine);
        }
        catch { /* audit must never break the endpoint */ }
    }

    private static string MaskArgs(string s)
    {
        if (s.Length > 500) s = s.Substring(0, 500) + "...";
        return Regex.Replace(
            s,
            "(\"(?:token|key|secret|password|passwd|pwd)\"\\s*:\\s*\")[^\"]*(\")",
            "$1" + "*" + "**" + "$2",
            RegexOptions.IgnoreCase);
    }

    private static void WriteResult(StreamWriter w, int id, object? result)
    {
        JsonObject obj = new() { ["id"] = id, ["ok"] = true };
        if (result != null)
            obj["result"] = JsonSerializer.SerializeToNode(result, result.GetType(), JsonOpts);
        w.WriteLine(JsonSerializer.Serialize(obj, JsonOpts));
    }

    private static void WriteError(StreamWriter w, int id, string error) =>
        w.WriteLine(JsonSerializer.Serialize(new JsonObject
        {
            ["id"] = id,
            ["ok"] = false,
            ["error"] = error,
        }, JsonOpts));
}