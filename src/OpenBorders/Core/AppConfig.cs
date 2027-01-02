using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenBorders.Core;

public enum NeighborSide
{
    Left = 0,
    Right = 1,
    Up = 2,
    Down = 3,
}

/// <summary>One configured neighbor machine in the grid.</summary>
public sealed class NeighborConfig
{
    /// <summary>Grid column offset from this machine (negative = left,
    /// positive = right). The matrix editor lays machines out on a 5x3 lattice
    /// (x: -2..2, y: -1..1), so grids can form horizontal/vertical lines and
    /// L-shapes — not just four neighbor slots like the original MWB matrix.</summary>
    public int GridX { get; set; }
    /// <summary>Grid row offset (screen coordinates: negative = up, positive = down).</summary>
    public int GridY { get; set; }

    /// <summary>Legacy v2.0.0 "side" field. Read once for migration into a
    /// grid cell, then dropped (nulls are not written). Never set by new code.</summary>
    [JsonPropertyName("side")]
    public NeighborSide? LegacySide { get; set; }

    /// <summary>Machine id 1..254, unique across the whole grid.</summary>
    public uint MachineId { get; set; }
    /// <summary>IP address or DNS/NetBIOS name of the neighbor.</summary>
    public string Host { get; set; } = "";
    /// <summary>Display name (informational; the real name comes from the handshake).</summary>
    public string Name { get; set; } = "";
    /// <summary>Optional per-neighbor port override (0 = use the grid-wide port).
    /// Only needed for unusual setups; the normal case is one port for all machines.</summary>
    public uint Port { get; set; }

    public bool IsConfigured => MachineId != 0 && Host.Trim().Length > 0;

    /// <summary>Direction from this machine toward the neighbor, derived from
    /// the grid position. Diagonal cells resolve to the dominant axis. Used for
    /// labels/menus and legacy compatibility — actual edge handoff goes through
    /// MonitorTopology.PickNeighborForExit, which is alignment-aware.</summary>
    public NeighborSide Side => (GridX, GridY) switch
    {
        (_, 0) when GridX != 0 => GridX > 0 ? NeighborSide.Right : NeighborSide.Left,
        (_, 0) => NeighborSide.Left, // (0,0) would be our own cell; stable fallback
        (0, _) when GridY != 0 => GridY > 0 ? NeighborSide.Down : NeighborSide.Up,
        _ => Math.Abs(GridX) >= Math.Abs(GridY)
            ? (GridX > 0 ? NeighborSide.Right : NeighborSide.Left)
            : (GridY > 0 ? NeighborSide.Down : NeighborSide.Up),
    };

    /// <summary>Legacy side → grid cell (migration + self-test seeding).</summary>
    public static (int X, int Y) CellForSide(NeighborSide side) => side switch
    {
        NeighborSide.Left => (-1, 0),
        NeighborSide.Right => (1, 0),
        NeighborSide.Up => (0, -1),
        _ => (0, 1), // Down (screen y+ is down)
    };
}

/// <summary>One operator-seeded static peer routing entry (AppConfig.StaticPeerAgents):
/// lets a brain reach a peer's agent endpoint WITHOUT that peer's share
/// checkbox — the operator pastes the peer's agent token into THIS machine's
/// config. Same trust level as AgentToken (local config file, never synced,
/// masked in audits). Mesh-shared credentials (AgentCred=21) overwrite the
/// entry on link-up; static entries survive link loss.</summary>
public sealed class StaticPeerAgent
{
    /// <summary>Peer machine id (1..254). 0 = invalid (entry skipped).</summary>
    public uint MachineId { get; set; }
    /// <summary>Display name (informational).</summary>
    public string Name { get; set; } = "";
    /// <summary>Peer's agent endpoint IP/hostname.</summary>
    public string Ip { get; set; } = "";
    /// <summary>Peer's agent endpoint TCP port (default 15411).</summary>
    public int Port { get; set; } = 15411;
    /// <summary>Peer's agent token. Empty = invalid (entry skipped).</summary>
    public string Token { get; set; } = "";
}

/// <summary>
/// Persistent configuration, stored as JSON in %APPDATA%\OpenBorders\config.json.
/// (The original MWB keeps its settings in HKCU\SOFTWARE\Microsoft\MouseWithoutBorders;
/// we use a plain file so the whole setup can be backed up, copied, or diffed.)
/// </summary>
public sealed class AppConfig
{
    public const int DefaultPort = 15200; // chosen to avoid clashing with the real MWB's 15100/15101
    public const int MinPort = 1024;
    public const int MaxPort = 65535;

    public uint MachineId { get; set; } = 1;
    public string MachineName { get; set; } = Environment.MachineName;
    public int Port { get; set; } = DefaultPort;
    /// <summary>The shared security key. Same value on every machine in the grid.</summary>
    public string Key { get; set; } = "";
    public bool ShareClipboard { get; set; } = true;
    /// <summary>Render-endpoint id (MMDevice.ID) whose output this machine
    /// streams to peers as grid audio. Empty = system default render endpoint.
    /// When the OpenBorders virtual-audio-cable driver is installed, its
    /// speaker endpoint can be pinned here so routed app audio rides the grid.</summary>
    public string AudioCaptureEndpointId { get; set; } = "";
    /// <summary>Render-endpoint id grid audio is played back on locally
    /// (viewer side). Empty = system default. Can be the cable's speaker
    /// endpoint or a physical output.</summary>
    public string AudioPlaybackEndpointId { get; set; } = "";
    /// <summary>M5: when true, frames exported by the MttVDD virtual display
    /// driver (named sections "Global\OpenBorders.FrameExport.n") are served
    /// as additional virtual monitors on the screen sideband. Additive field:
    /// older configs omit it (defaults false).</summary>
    public bool VirtualMonitorsEnabled { get; set; } = false;
    /// <summary>Where files dropped onto a remote screen land on THIS machine.
    /// Null/empty =&gt; %USERPROFILE%\Downloads\OpenBorders. Additive field:
    /// older configs simply omit it (WhenWritingNull).</summary>
    public string? FileDropDir { get; set; }
    /// <summary>Agent mode (debug): token-authenticated TCP control endpoint
    /// (docs/AGENT_MODE.md) so an AI agent / obctl can operate this machine.
    /// OFF by default; every call is audit-logged to agent-audit.log.</summary>
    public bool AgentModeEnabled { get; set; } = false;
    /// <summary>Agent endpoint TCP port. 0 = ephemeral (tests only).</summary>
    public int AgentPort { get; set; } = 15411;
    /// <summary>Shared token for agent auth. Generated on first enable in Setup.</summary>
    public string AgentToken { get; set; } = "";
    /// <summary>Optional: restrict the agent endpoint bind to this local IP
    /// (empty = all interfaces). Debug feature - keep the token secret.</summary>
    public string? AgentBind { get; set; }
    /// <summary>Agent dry-run mode (freefall-style default): input-injecting
    /// agent methods (click/move/scroll/type/key/drag/mouse_*/open) are
    /// planned + audit-logged but never injected while true.</summary>
    public bool AgentDryRun { get; set; } = true;
    /// <summary>Brain mode (freefall variant): this PC hosts the grid
    /// orchestrator - the operator talks to the brain, the brain routes
    /// actions to peer machines' agent endpoints (docs/BRAIN_MODE.md).
    /// OFF by default; loopback bind by default; every call audit-logged.</summary>
    public bool BrainModeEnabled { get; set; } = false;
    /// <summary>Brain endpoint TCP port. 0 = ephemeral (tests only).</summary>
    public int BrainPort { get; set; } = 15412;
    /// <summary>Shared token for brain auth. Generated on first enable in Setup.
    /// Empty = the endpoint fails closed and refuses to start.</summary>
    public string BrainToken { get; set; } = "";
    /// <summary>Require token auth on the brain endpoint. Default OFF (open
    /// access) so local orchestration needs no token; the brain binds loopback
    /// unless BrainBind says otherwise, so open access stays machine-local. Set
    /// true to force token auth (an empty BrainToken then fails closed, as before).</summary>
    public bool BrainAuthEnabled { get; set; } = false;
    /// <summary>Brain bind address. Default loopback - the brain can drive the
    /// whole grid, so LAN exposure (a specific local IP) must be deliberate.</summary>
    public string BrainBind { get; set; } = "127.0.0.1";
    /// <summary>Share this machine's agent token with grid peers over the
    /// encrypted mesh link (on link-up) so a peer's brain can route to our
    /// agent endpoint. OFF by default - explicit opt-in per machine.</summary>
    public bool AgentShareWithGrid { get; set; } = false;
    /// <summary>Require a token on the agent endpoint (v2.6.27). FALSE
    /// (default) = OPEN endpoint for testing: no token needed to connect,
    /// route, or share creds, and credential shares flow even without
    /// AgentShareWithGrid. TRUE = token auth as before. Brain auth has its
    /// own switch (BrainAuthEnabled).</summary>
    public bool AgentAuthEnabled { get; set; } = false;
    /// <summary>Static peer agent credentials (v2.5.1): operator-seeded
    /// routing entries so this machine's brain can reach a peer's agent
    /// endpoint WITHOUT the peer's share checkbox (e.g. a peer stuck on an
    /// old build). Additive field: older configs omit it (empty list).</summary>
    public List<StaticPeerAgent> StaticPeerAgents { get; set; } = new();
    /// <summary>v2.6 swarm: honor the master's canonical layout (roster
    /// adoption). Uncheck for dev work - the machine keeps its LOCAL layout
    /// and tells the master it is unsynced (edges/behavior may glitch).</summary>
    public bool SwarmLayoutSync { get; set; } = true;
    /// <summary>v2.6 swarm: notify when a LAN machine probes for pairing
    /// windows (resident watcher; "someone is scanning" popup).</summary>
    public bool ProbeNotify { get; set; } = true;
    /// <summary>v2.6 swarm: IPs the operator chose "don't ask again" for -
    /// probe notifications from these are silently dropped.</summary>
    public List<string> ProbeNotifyIgnoreIps { get; set; } = new();

    /// <summary>v2.6.5 kill switch: input control (mouse/keyboard forwarding,
    /// injection, edge handoffs) for this machine. Default on. Off = this
    /// machine is input-neutral but stays meshed/agented for debugging.
    /// Toggled from the tray menu or remotely via agent method
    /// set_input_control. Persisted so a restart doesn't silently re-enable.</summary>
    public bool InputControlEnabled { get; set; } = true;

    /// <summary>v2.6.7 absolute layout: THIS machine's canonical cell from the
    /// swarm roster (master = (0,0) = the lattice center on EVERY screen).
    /// Neighbors store ABSOLUTE cells; the UI draws this machine's topology at
    /// (SelfGridX, SelfGridY); handoff geometry resolves directions relative
    /// to it. Default (0,0) = legacy relative layout, so unsynced/dev machines
    /// keep their old self-centered behavior unchanged.</summary>
    public int SelfGridX { get; set; } = 0;
    public int SelfGridY { get; set; } = 0;
    public bool FirstRun { get; set; } = true;
    public List<NeighborConfig> Neighbors { get; set; } = new();

    /// <summary>Warp zones (v2.1): per-side edge bands that gate AND aim the
    /// cursor handoff. Empty list = classic full-edge handoff (default).</summary>
    public List<WarpZone> WarpZones { get; set; } = new();

    /// <summary>The enabled warp zone for a side, if any.</summary>
    public WarpZone? ZoneFor(NeighborSide side) =>
        WarpZones.Find(z => z.Enabled && z.Side == side);

    /// <summary>When set, Save() writes HERE instead of the real
    /// %APPDATA%\OpenBorders\config.json. Only the self-test uses this — test
    /// configs must never clobber the user's real grid config (a pairing
    /// self-test once did exactly that). Not serialized.</summary>
    [JsonIgnore]
    public string? SavePathOverride { get; set; }

    public static string ConfigPath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "OpenBorders");
            return Path.Combine(dir, "config.json");
        }
    }

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                AppConfig? cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    MigrateGrid(cfg);
                    return cfg;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log($"config load failed ({ex.Message}); using defaults");
        }
        AppConfig fresh = new();
        fresh.MachineName = Environment.MachineName;
        fresh.Key = GenerateKey();
        return fresh;
    }

    public void Save()
    {
        string path = SavePathOverride ?? ConfigPath;
        string? dir = Path.GetDirectoryName(path);
        Directory.CreateDirectory(dir!);
        try
        {
            // Cheap insurance: keep the previous content as .bak so a bad
            // write is always recoverable.
            if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
        }
        catch { /* backup is best-effort */ }
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>v2.0.0 configs stored one "side" per neighbor. Convert those to
    /// grid cells (Left→(-1,0), Right→(1,0), Up→(0,-1), Down→(0,1)) so old
    /// grids keep working on top of the line/L-capable placement model. Runs
    /// on every Load; the legacy field is dropped on the next Save.</summary>
    internal static void MigrateGrid(AppConfig cfg)
    {
        foreach (NeighborConfig n in cfg.Neighbors)
        {
            if (n.GridX == 0 && n.GridY == 0 && n.LegacySide != null)
                (n.GridX, n.GridY) = NeighborConfig.CellForSide(n.LegacySide.Value);
            n.LegacySide = null;
        }
    }

    /// <summary>Generate a 20-char key from unambiguous character sets
    /// (no 0/O, 1/l/I, no quotes) so it can be read aloud or typed by hand —
    /// same idea as the original MWB's key generator.</summary>
    public static string GenerateKey()
    {
        const string Lower = "abcdefghjkmnpqrstuvxyz";
        const string Upper = "ABCDEFGHJKMNPQRSTUVXYZ";
        const string Digits = "23456789";
        const string Symbols = "~!@#$%^*()_-+=:;<,>.?/";
        const string All = Lower + Upper + Digits + Symbols;
        Span<char> chars = stackalloc char[20];
        // Guarantee at least one of each class, then fill randomly.
        chars[0] = Lower[Random.Shared.Next(Lower.Length)];
        chars[1] = Upper[Random.Shared.Next(Upper.Length)];
        chars[2] = Digits[Random.Shared.Next(Digits.Length)];
        chars[3] = Symbols[Random.Shared.Next(Symbols.Length)];
        for (int i = 4; i < 20; i++)
            chars[i] = All[Random.Shared.Next(All.Length)];
        return new string(chars);
    }

    /// <summary>Validate the whole grid config. Returns list of human-readable
    /// problems (empty = ok). Shown in the setup UI and the tray tooltip.</summary>
    public List<string> Validate()
    {
        List<string> problems = new();
        if (MachineId == 0 || MachineId > 254)
            problems.Add("This machine's id must be between 1 and 254.");
        if (Port < MinPort || Port > MaxPort)
            problems.Add($"Port must be between {MinPort} and {MaxPort}.");
        if (string.IsNullOrWhiteSpace(Key) || Key.Length < 12)
            problems.Add("The security key must be at least 12 characters (same on every machine).");
        if (string.IsNullOrWhiteSpace(MachineName))
            problems.Add("This machine needs a name.");

        var seenIds = new HashSet<uint> { MachineId };
        // v2.6.9: absolute layout — own cell is (SelfGridX, SelfGridY), NOT a
        // hardcoded (0,0): the master legitimately sits at (0,0) on EVERY
        // guest's map, and the old check forced the setup page on every guest
        // at start ("Neighbor 'ripper' sits on this machine's own cell").
        var seenCells = new HashSet<(int, int)> { (SelfGridX, SelfGridY) };
        foreach (NeighborConfig n in Neighbors.Where(n => n.IsConfigured))
        {
            if (n.MachineId == 0 || n.MachineId > 254)
                problems.Add($"Neighbor '{n.Name}' has an invalid machine id.");
            else if (!seenIds.Add(n.MachineId))
                problems.Add($"Machine id {n.MachineId} is used by more than one machine in the grid.");
            if (n.GridX == SelfGridX && n.GridY == SelfGridY)
                problems.Add($"Neighbor '{n.Name}' sits on this machine's own cell ({SelfGridX},{SelfGridY}) — move it in the matrix.");
            else if (!seenCells.Add((n.GridX, n.GridY)))
                problems.Add($"Two neighbors occupy cell ({n.GridX},{n.GridY}) — drag one to a different cell.");
            if (n.Host.Trim().Length == 0)
                problems.Add($"Neighbor '{n.Name}' has no host (IP or name).");
        }
        return problems;
    }

    private static void Log(string msg)
    {
        try
        {
            string dir = Path.GetDirectoryName(ConfigPath)!;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "openborders.log"),
                $"{DateTime.UtcNow:O} {msg}{Environment.NewLine}");
        }
        catch { /* logging must never crash the app */ }
    }
}