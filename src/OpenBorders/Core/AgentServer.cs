using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenBorders.Input;

namespace OpenBorders.Core;

/// <summary>
/// "Agent mode": a small TCP JSON-lines control endpoint that lets an AI
/// agent (or any token holder) operate this machine over the LAN - screen
/// capture, input injection, shell commands. This is the multi-box brain
/// stem: one orchestrator drives many OpenBorders clients, Skydive-style.
///
/// OFF by default, toggled in Setup (prominent "Agent mode (debug)" card).
/// Every call - including auth failures - is appended to agent-audit.log
/// next to config.json. Raw TcpListener + newline-delimited JSON instead of
/// HTTP: HttpListener would need an admin urlacl reservation for a LAN bind,
/// and this stays dependency-free.
///
/// Wire protocol v1:
///   C-&gt;S: {"method":"***","token":"<token>"}      (first line; failure closes)
///   S-&gt;C: {"ok":true,"machine":...,"version":...,"monitors":N}
///          or {"ok":false,"error":"auth failed"}
///   C-&gt;S: {"id":N,"method":"m","args":{...}}
///   S-&gt;C: {"id":N,"ok":true,"result":{...}} or {"id":N,"ok":false,"error":"..."}
///
/// Methods v1: ping, list_monitors, capture, click, move, scroll, type, key,
///             shell, open, release_input.
///
/// Security posture (explicit debug feature): token required (fail-closed if
/// empty), bind can be restricted to one local IP via AgentBind, concurrent
/// shell calls capped, every call audit-logged with secret-looking arg values
/// masked. The toggle is prominent in Setup and the log path is shown there.
/// </summary>
public sealed class AgentServer : IDisposable
{
    public event Action<string>? StatusMessage;

    /// <summary>Actual listening port (differs from config when 0 = ephemeral, used by tests).</summary>
    public int ListenPort { get; private set; }
    public bool Running { get; private set; }
    public string AuditPath { get; private set; } = "";

    /// <summary>Test hook (self-test): redirect the audit log away from the real one.</summary>
    internal string? AuditPathOverride;

    private readonly AppConfig _cfg;
    private TcpListener? _listener;
    private readonly object _auditLock = new();
    private readonly object _connsLock = new();
    private readonly List<Thread> _connThreads = new();
    private readonly List<TcpClient> _liveConns = new();
    private DateTime _startedUtc;
    private int _shellRunning;

    private const int MaxShellConcurrent = 2;
    private const int MaxConns = 8;
    private const int MaxRequestLine = 64 * 1024;
    private const int IdleTimeoutMs = 120_000;
    private const int MaxTextChars = 4096;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public AgentServer(AppConfig cfg) { _cfg = cfg; }

    private static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0";

    // ------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------

    public void Start()
    {
        if (Running) return;
        if (string.IsNullOrWhiteSpace(_cfg.AgentToken))
            throw new InvalidOperationException(
                "agent token is not set - enable agent mode in Setup first");

        IPAddress bind = IPAddress.Any;
        if (!string.IsNullOrWhiteSpace(_cfg.AgentBind))
        {
            if (!IPAddress.TryParse(_cfg.AgentBind.Trim(), out IPAddress? parsed) || parsed == null)
                throw new InvalidOperationException($"AgentBind is not a valid IP: {_cfg.AgentBind}");
            bind = parsed;
        }

        _listener = new TcpListener(bind, _cfg.AgentPort <= 0 ? 0 : _cfg.AgentPort);
        _listener.Start();
        ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        string dir = Path.GetDirectoryName(AppConfig.ConfigPath) ?? ".";
        AuditPath = AuditPathOverride ?? Path.Combine(dir, "agent-audit.log");
        _startedUtc = DateTime.UtcNow;
        Running = true;

        Thread accept = new(AcceptLoop) { IsBackground = true, Name = "ob-agent-accept" };
        lock (_connsLock) _connThreads.Add(accept);
        accept.Start();

        StatusMessage?.Invoke(
            $"agent mode listening on {bind}:{ListenPort} (token auth; audit log {AuditPath})");
        if (_cfg.AgentPort > 0) TryOpenAgentFirewallPort();
    }

    /// <summary>Best effort: allow inbound TCP for the agent port so peers can
    /// reach the endpoint (same posture as Program.TryOpenFirewallPorts -
    /// needs admin to succeed, silently skipped otherwise; the README
    /// documents the manual netsh one-liner).</summary>
    private void TryOpenAgentFirewallPort()
    {
        try
        {
            string name = $"OpenBorders agent (TCP {_cfg.AgentPort})";
            // Only add when missing (netsh would otherwise accumulate duplicates).
            using Process? check = Process.Start(new ProcessStartInfo("netsh",
                $"advfirewall firewall show rule name=\"{name}\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            string output = string.Empty;
            if (check != null)
            {
                try { output = check.StandardOutput.ReadToEnd(); }
                catch { output = "OK"; } // pipe race — treat as "exists", skip adding
            }
            check?.WaitForExit(3000);
            if (output.Contains("No rules match"))
            {
                using Process? add = Process.Start(new ProcessStartInfo("netsh",
                    $"advfirewall firewall add rule name=\"{name}\" dir=in action=allow protocol=TCP localport={_cfg.AgentPort}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                add?.WaitForExit(3000); // fails silently without admin — fine
            }
        }
        catch { /* best effort — never break the endpoint */ }
    }

    public void Stop()
    {
        if (!Running) return;
        Running = false;
        try { _listener?.Stop(); } catch { }
        lock (_connsLock)
        {
            foreach (TcpClient c in _liveConns.ToArray())
                try { c.Close(); } catch { }
            _liveConns.Clear();
        }
        StatusMessage?.Invoke("agent mode stopped");
    }

    public void Dispose() => Stop();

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
                if (_connThreads.Count(t => t.IsAlive && t.Name == "ob-agent-accept") >= 1 &&
                    _liveConns.Count >= MaxConns)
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

            Thread t = new(() => HandleConnection(conn))
            { IsBackground = true, Name = "ob-agent-conn" };
            lock (_connsLock) _connThreads.Add(t);
            t.Start();
        }
    }

    // ------------------------------------------------------------------
    // Connection handling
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

                // First line must be auth; everything after is calls.
                string? first = reader.ReadLine();
                if (first == null || !Running) return;

                string token = "";
                try { token = JsonNode.Parse(first)?["token"]?.GetValue<string>() ?? ""; }
                catch { }

                byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(token));
                byte[] b = SHA256.HashData(Encoding.UTF8.GetBytes(_cfg.AgentToken));
                if (!CryptographicOperations.FixedTimeEquals(a, b))
                {
                    Audit(conn, "auth", "", false, "auth failed", 0);
                    writer.WriteLine("{\"ok\":false,\"error\":\"auth failed\"}");
                    return;
                }
                Audit(conn, "auth", "", true, "", 0);

                int mons = 0;
                try { mons = MonitorTopology.GetLocalMonitors().Count; } catch { }
                writer.WriteLine(JsonSerializer.Serialize(new JsonObject
                {
                    ["ok"] = true,
                    ["machine"] = _cfg.MachineName,
                    ["machine_id"] = _cfg.MachineId,
                    ["version"] = Version,
                    ["monitors"] = mons,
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
                        object? result = Dispatch(method, args, out string? error);
                        long ms = (long)(DateTime.UtcNow - t0).TotalMilliseconds;
                        Audit(conn, method, Summarize(args), error == null, error ?? "", ms);
                        if (error != null) WriteError(writer, id, error);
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

    private static void WriteResult(StreamWriter w, int id, object? result) =>
        w.WriteLine(JsonSerializer.Serialize(new JsonObject
        {
            ["id"] = id,
            ["ok"] = true,
            ["result"] = result == null ? null : JsonSerializer.SerializeToNode(result, JsonOpts),
        }, JsonOpts));

    private static void WriteError(StreamWriter w, int id, string error) =>
        w.WriteLine(JsonSerializer.Serialize(new JsonObject
        {
            ["id"] = id,
            ["ok"] = false,
            ["error"] = error,
        }, JsonOpts));

    // ------------------------------------------------------------------
    // Method dispatch
    // ------------------------------------------------------------------

    private object? Dispatch(string method, JsonNode? args, out string? error)
    {
        error = null;
        switch (method)
        {
            case "ping":
                return new
                {
                    machine = _cfg.MachineName,
                    machine_id = _cfg.MachineId,
                    version = Version,
                    uptime_s = (int)(DateTime.UtcNow - _startedUtc).TotalSeconds,
                    monitors = SafeMonitors().Count,
                    agent = "ob-agent/1",
                };

            case "list_monitors":
            {
                var mons = SafeMonitors();
                if (mons.Count == 0) { error = "no monitors visible"; return null; }
                return mons.Select((m, i) => (object)new
                {
                    index = i,
                    left = m.Left,
                    top = m.Top,
                    width = m.Width,
                    height = m.Height,
                    primary = m.IsPrimary,
                }).ToArray();
            }

            case "capture":
                return Capture(args, ref error);

            case "click":
                return ClickOrMove(args, true, ref error);

            case "move":
                return ClickOrMove(args, false, ref error);

            case "scroll":
                return Scroll(args, ref error);

            case "type":
                return TypeText(args, ref error);

            case "key":
                return KeyCombo(args, ref error);

            case "shell":
                return Shell(args, ref error);

            case "open":
                return OpenTarget(args, ref error);

            case "release_input":
                Injector.ReleaseAll();
                return new { released = true };

            default:
                error = "unknown method: " + method;
                return null;
        }
    }

    private List<MonitorRect> SafeMonitors()
    {
        try { return MonitorTopology.GetLocalMonitors(); }
        catch { return new List<MonitorRect>(); }
    }

    /// <summary>Virtual-desktop bounds (union of all monitors) for normalization.</summary>
    private static (int left, int top, int right, int bottom) VirtualBounds(List<MonitorRect> mons)
    {
        int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
        foreach (var m in mons)
        {
            l = Math.Min(l, m.Left); t = Math.Min(t, m.Top);
            r = Math.Max(r, m.Right); b = Math.Max(b, m.Bottom);
        }
        return (l, t, r, b);
    }

    private static int ClampNorm(int px, int origin, int span) =>
        (int)Math.Clamp((long)(px - origin) * 65535 / Math.Max(1, span), 0, 65535);

    private static int GetInt(JsonNode? args, string name, int def)
    {
        try { return args?[name]?.GetValue<int>() ?? def; } catch { return def; }
    }

    private static string? GetStr(JsonNode? args, string name)
    {
        try { return args?[name]?.GetValue<string>(); } catch { return null; }
    }

    // ------------------------------------------------------------------
    // Methods
    // ------------------------------------------------------------------

    private object Capture(JsonNode? args, ref string? error)
    {
        var mons = SafeMonitors();
        if (mons.Count == 0) { error = "no monitors visible"; return new { }; }
        int idx = GetInt(args, "monitor", 0);
        if (idx < 0 || idx >= mons.Count) { error = $"monitor {idx} out of range (0..{mons.Count - 1})"; return new { }; }
        int maxWidth = GetInt(args, "max_width", 1280); // 0 = full size
        MonitorRect m = mons[idx];

        using Bitmap full = new(m.Width, m.Height, PixelFormat.Format24bppRgb);
        using (Graphics g = Graphics.FromImage(full))
            g.CopyFromScreen(m.Left, m.Top, 0, 0, full.Size);

        Bitmap output = full;
        Bitmap? scaled = null;
        try
        {
            if (maxWidth > 0 && full.Width > maxWidth)
            {
                scaled = new Bitmap(Math.Max(1, maxWidth), Math.Max(1, full.Height * maxWidth / full.Width));
                using (Graphics g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(full, 0, 0, scaled.Width, scaled.Height);
                }
                output = scaled;
            }
            using MemoryStream ms = new();
            output.Save(ms, ImageFormat.Png);
            byte[] png = ms.ToArray();
            return new
            {
                monitor = idx,
                width = output.Width,
                height = output.Height,
                bytes = png.Length,
                png_b64 = Convert.ToBase64String(png),
            };
        }
        finally { scaled?.Dispose(); }
    }

    private object ClickOrMove(JsonNode? args, bool click, ref string? error)
    {
        var mons = SafeMonitors();
        if (mons.Count == 0) { error = "no monitors visible"; return new { }; }
        int x = GetInt(args, "x", 0);
        int y = GetInt(args, "y", 0);
        int? monIdx = null;
        try { monIdx = args?["monitor"] is not null ? args["monitor"]!.GetValue<int>() : null; } catch { }

        int ax = x, ay = y;
        if (monIdx.HasValue)
        {
            if (monIdx < 0 || monIdx >= mons.Count) { error = $"monitor {monIdx} out of range"; return new { }; }
            ax = mons[monIdx.Value].Left + x;
            ay = mons[monIdx.Value].Top + y;
        }

        var vd = VirtualBounds(mons);
        int nx = ClampNorm(ax, vd.left, vd.right - vd.left);
        int ny = ClampNorm(ay, vd.top, vd.bottom - vd.top);
        Injector.MoveAbsolute(nx, ny);
        Thread.Sleep(20);

        if (!click)
            return new { moved_to = new { x = ax, y = ay }, normalized = new { nx, ny } };

        string button = (GetStr(args, "button") ?? "left").ToLowerInvariant();
        bool dbl = GetInt(args, "double", 0) != 0;
        (uint down, uint up) = button switch
        {
            "right" => (Native.MOUSEEVENTF_RIGHTDOWN, Native.MOUSEEVENTF_RIGHTUP),
            "middle" => (Native.MOUSEEVENTF_MIDDLEDOWN, Native.MOUSEEVENTF_MIDDLEUP),
            _ => (Native.MOUSEEVENTF_LEFTDOWN, Native.MOUSEEVENTF_LEFTUP),
        };
        int passes = dbl ? 2 : 1;
        for (int i = 0; i < passes; i++)
        {
            Injector.Button(down);
            Thread.Sleep(40);
            Injector.Button(up);
            if (i + 1 < passes) Thread.Sleep(70);
        }
        return new { clicked = new { x = ax, y = ay }, button, double_click = dbl };
    }

    private object Scroll(JsonNode? args, ref string? error)
    {
        int notches = GetInt(args, "delta", 3); // + = up (away from user), - = down
        if (notches == 0) { error = "delta must be non-zero"; return new { }; }
        if (notches > 64 || notches < -64) { error = "delta out of range (-64..64)"; return new { }; }

        // Optional: position the cursor first.
        if (args?["x"] is not null && args?["y"] is not null)
            ClickOrMove(args, false, ref error); // error already set if any; ignore result

        Injector.Wheel(notches * 120);
        return new { scrolled = notches * 120 };
    }

    private object TypeText(JsonNode? args, ref string? error)
    {
        string? text = GetStr(args, "text");
        if (string.IsNullOrEmpty(text)) { error = "text is required"; return new { }; }
        if (text.Length > MaxTextChars) { error = $"text too long (max {MaxTextChars})"; return new { }; }

        // KEYEVENTF_UNICODE: layout-independent, no VK mapping needed.
        foreach (char ch in text)
        {
            Injector.Key(0, ch, (int)Native.KEYEVENTF_UNICODE);
            Injector.Key(0, ch, (int)(Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP));
            Thread.Sleep(6);
        }
        return new { typed = text.Length };
    }

    private static int? VkForToken(string tok)
    {
        switch (tok.ToLowerInvariant())
        {
            case "ctrl": case "control": return 0x11;
            case "alt": return 0x12;
            case "shift": return 0x10;
            case "win": case "windows": case "meta": return 0x5B;
            case "enter": case "return": return 0x0D;
            case "tab": return 0x09;
            case "esc": case "escape": return 0x1B;
            case "space": return 0x20;
            case "backspace": return 0x08;
            case "delete": case "del": return 0x2E;
            case "insert": case "ins": return 0x2D;
            case "home": return 0x24;
            case "end": return 0x23;
            case "pageup": case "page_up": return 0x21;
            case "pagedown": case "page_down": return 0x22;
            case "up": return 0x26;
            case "down": return 0x28;
            case "left": return 0x25;
            case "right": return 0x27;
            case "minus": return 0xBD;
            case "plus": return 0xBB;
            case "comma": return 0xBC;
            case "period": return 0xBE;
        }
        if (tok.Length == 1)
        {
            char c = char.ToUpperInvariant(tok[0]);
            if (c >= 'A' && c <= 'Z') return c;
            if (c >= '0' && c <= '9') return c;
        }
        if (tok.Length >= 2 && tok.Length <= 3 &&
            tok[0] == 'f' && int.TryParse(tok.Substring(1), out int f) && f >= 1 && f <= 24)
            return 0x70 + f - 1;
        return null;
    }

    private object KeyCombo(JsonNode? args, ref string? error)
    {
        string? combo = GetStr(args, "combo");
        if (string.IsNullOrWhiteSpace(combo)) { error = "combo is required (e.g. \"ctrl+shift+s\")"; return new { }; }
        if (combo.Length > 128) { error = "combo too long"; return new { }; }

        string[] parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) { error = "combo parsed to nothing"; return new { }; }

        var vks = new List<int>();
        foreach (string p in parts)
        {
            int? vk = VkForToken(p);
            if (vk == null) { error = "unknown key in combo: " + p; return new { }; }
            vks.Add(vk.Value);
        }

        int Scan(int vk) => Native.MapVirtualKey((uint)vk, Native.MAPVK_VK_TO_VSC);

        // Modifiers down (in order given), main key (last token) down/up, modifiers up (reverse).
        var mods = vks.Count > 1 ? vks.Take(vks.Count - 1).ToList() : new List<int>();
        int main = vks[vks.Count - 1];

        foreach (int vk in mods) { Injector.Key(vk, Scan(vk), 0); Thread.Sleep(10); }
        Injector.Key(main, Scan(main), 0);
        Thread.Sleep(25);
        Injector.Key(main, Scan(main), (int)Native.KEYEVENTF_KEYUP);
        for (int i = mods.Count - 1; i >= 0; i--)
        {
            Injector.Key(mods[i], Scan(mods[i]), (int)Native.KEYEVENTF_KEYUP);
            Thread.Sleep(10);
        }
        return new { combo, keys = vks };
    }

    private object Shell(JsonNode? args, ref string? error)
    {
        string? command = GetStr(args, "command");
        if (string.IsNullOrWhiteSpace(command)) { error = "command is required"; return new { }; }
        string shellType = (GetStr(args, "shell_type") ?? "cmd").ToLowerInvariant();
        int timeoutMs = Math.Clamp(GetInt(args, "timeout_ms", 15000), 1000, 120_000);
        string? cwd = GetStr(args, "cwd");

        if (Interlocked.Increment(ref _shellRunning) > MaxShellConcurrent)
        {
            Interlocked.Decrement(ref _shellRunning);
            error = $"too many concurrent shells (max {MaxShellConcurrent})";
            return new { };
        }
        try
        {
            bool ps = shellType == "ps" || shellType == "powershell";
            var psi = new ProcessStartInfo
            {
                FileName = ps ? "powershell.exe" : "cmd.exe",
                Arguments = ps
                    ? "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + command.Replace("\"", "\\\"") + "\""
                    : "/c " + command,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = string.IsNullOrWhiteSpace(cwd)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                    : cwd,
            };

            var sbOut = new StringBuilder();
            var sbErr = new StringBuilder();
            using Process p = new();
            using (p)
            {
                p.StartInfo = psi;
                p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sbOut) sbOut.AppendLine(e.Data); };
                p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sbErr) sbErr.AppendLine(e.Data); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                bool exited = p.WaitForExit(timeoutMs);
                if (!exited)
                {
                    try { p.Kill(true); } catch { }
                    error = $"command timed out after {timeoutMs} ms";
                    return new { timed_out = true };
                }
                p.WaitForExit(); // let async readers drain

                string Trunc(StringBuilder sb, int cap)
                {
                    lock (sb)
                    {
                        if (sb.Length <= cap) return sb.ToString();
                        return sb.ToString(0, cap) + "\n...[truncated]";
                    }
                }
                return new
                {
                    exit_code = p.ExitCode,
                    stdout = Trunc(sbOut, 256 * 1024),
                    stderr = Trunc(sbErr, 64 * 1024),
                    timed_out = false,
                };
            }
        }
        finally
        {
            Interlocked.Decrement(ref _shellRunning);
        }
    }

    private object OpenTarget(JsonNode? args, ref string? error)
    {
        string? target = GetStr(args, "target");
        if (string.IsNullOrWhiteSpace(target)) { error = "target is required"; return new { }; }
        if (target.Length > 1024) { error = "target too long"; return new { }; }
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return new { started = true, target };
        }
        catch (Exception ex)
        {
            error = "open failed: " + ex.Message;
            return new { };
        }
    }

    // ------------------------------------------------------------------
    // Audit
    // ------------------------------------------------------------------

    private void Audit(TcpClient conn, string method, string argsJson, bool ok, string error, long ms)
    {
        string remote = "?";
        try { remote = conn.Client.RemoteEndPoint?.ToString() ?? "?"; } catch { }
        string line = string.Join(" | ",
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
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

    private static string Summarize(JsonNode? args)
    {
        if (args == null) return "";
        try { return args.ToJsonString(); } catch { return "?"; }
    }

    private static string MaskArgs(string s)
    {
        if (s.Length > 500) s = s.Substring(0, 500) + "...";
        return Regex.Replace(
            s,
            "(\"(?:token|key|secret|password|passwd|pwd)\"\\s*:\\s*\")[^\"]*(\")",
            "$1***$2",
            RegexOptions.IgnoreCase);
    }
}
