using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using OpenBorders.Protocol;

namespace OpenBorders.Core;

/// <summary>One member of the swarm roster (wire: SwarmRoster=22, v2.6).</summary>
public sealed class SwarmMember
{
    public uint Id;
    public string Name = "";
    public string Ip = "";
    /// <summary>Mesh port (default 15200).</summary>
    public int Port;
    /// <summary>Canonical grid cell, MASTER-relative (the master's own cell is (0,0)).</summary>
    public int GridX;
    public int GridY;
    public byte Flags;
}

/// <summary>Roster codec + the pure layout math that drives unified-grid
/// adoption (hermitely testable — SelfTest step29).

/// Design (docs/SWARM.md): the MASTER is the brain machine (BrainModeEnabled).
/// The master broadcasts the canonical roster (its own cell = origin, neighbors
/// keep their configured cells) on every link-up, throttled to 1/s — that one
/// trigger covers pairing grants, key rotation, and layout drags (all of them
/// end in link-ups). A peer adopts the roster with ABSOLUTE neighbor cells
/// (canonical, master at (0,0) — v2.6.7: the SAME layout on every screen,
/// nobody re-centers), stores its own canonical cell (SelfGridX/Y), persists
/// them, and reloads the mesh so links dial every swarm member — the whole
/// grid then sees one unified layout and edge handoffs work machine-to-
/// machine, not just through the master.
/// The Unchanged() diff makes adoption idempotent: master rebroadcasts on
/// link-up, peer diffs, nothing changed, no reload — no feedback loop.
/// Old builds parse the unknown packet type as empty and ignore it.
/// </summary>
public static class SwarmRosterCodec
{
    public const int Version = 1;

    // Per-member flags (master-generated; see docs/SWARM.md).
    public const byte FMaster = 1;       // member is the swarm master (broadcast origin)
    public const byte FSyncEnabled = 2;  // member honors the canonical layout (dev: can be off)
    public const byte FCanTakeFocus = 4; // member may commandeer input focus (policy — enforced v2.6.1)
    public const byte FAgentReady = 8;   // member's agent credential is in the grid registry

    /// <summary>Encode the roster. Layout: [u32 version][u32 masterId][u16 count]
    /// then per member: [u32 id][u16 nameLen][name UTF-8][u16 ipLen][ip UTF-8]
    /// [i32 port][i16 gridX][i16 gridY][u8 flags].</summary>
    public static byte[] Build(uint masterId, IReadOnlyList<SwarmMember> members)
    {
        using MemoryStream ms = new();
        using BinaryWriter w = new(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Version);
        w.Write(masterId);
        w.Write((ushort)members.Count);
        foreach (SwarmMember m in members)
        {
            w.Write(m.Id);
            byte[] name = System.Text.Encoding.UTF8.GetBytes(m.Name ?? "");
            w.Write((ushort)name.Length);
            w.Write(name);
            byte[] ip = System.Text.Encoding.UTF8.GetBytes(m.Ip ?? "");
            w.Write((ushort)ip.Length);
            w.Write(ip);
            w.Write(m.Port);
            w.Write((short)m.GridX);
            w.Write((short)m.GridY);
            w.Write(m.Flags);
        }
        return ms.ToArray();
    }

    /// <summary>Decode; null on malformed / wrong-version / truncated input
    /// (callers treat null as "ignore this packet").</summary>
    public static (uint MasterId, List<SwarmMember> Members)? Parse(byte[]? payload)
    {
        if (payload == null || payload.Length < 10) return null;
        try
        {
            int pos = 0;
            uint ReadU32() { uint v = BitConverter.ToUInt32(payload, pos); pos += 4; return v; }
            ushort ReadU16() { ushort v = BitConverter.ToUInt16(payload, pos); pos += 2; return v; }
            int ReadI32() { int v = BitConverter.ToInt32(payload, pos); pos += 4; return v; }
            int ReadI16() { int v = BitConverter.ToInt16(payload, pos); pos += 2; return v; }
            string ReadStr(int len) { string s = System.Text.Encoding.UTF8.GetString(payload, pos, len); pos += len; return s; }

            int ver = (int)ReadU32();
            if (ver != Version) return null;
            uint masterId = ReadU32();
            int count = ReadU16();
            if (count > 64) return null;
            var members = new List<SwarmMember>(count);
            for (int i = 0; i < count; i++)
            {
                SwarmMember m = new();
                m.Id = ReadU32();
                int nlen = ReadU16();
                if (pos + nlen > payload.Length) return null;
                m.Name = ReadStr(nlen);
                int iplen = ReadU16();
                if (pos + iplen > payload.Length) return null;
                m.Ip = ReadStr(iplen);
                m.Port = ReadI32();
                m.GridX = ReadI16();
                m.GridY = ReadI16();
                if (pos >= payload.Length) return null;
                m.Flags = payload[pos++];
                members.Add(m);
            }
            return (masterId, members);
        }
        catch { return null; }
    }

    /// <summary>Translate a canonical roster into THIS machine's neighbor view.
    /// v2.6.7: cells stay ABSOLUTE (canonical, master-relative) — every
    /// machine's UI shows the SAME grid (master centered) instead of each
    /// machine re-centering itself. Null when the roster does not include me
    /// (malformed / a different swarm generation).</summary>
    public static List<NeighborConfig>? PeerViews(uint myId, List<SwarmMember> members)
    {
        SwarmMember? me = null;
        foreach (SwarmMember m in members) if (m.Id == myId) { me = m; break; }
        if (me == null) return null;
        var views = new List<NeighborConfig>();
        foreach (SwarmMember m in members)
        {
            if (m.Id == myId || m.Id == 0 || m.Id > MachineIds.Max) continue;
            views.Add(new NeighborConfig
            {
                MachineId = m.Id,
                Name = m.Name ?? "",
                Host = m.Ip ?? "",
                Port = (uint)(m.Port > 0 ? m.Port : AppConfig.DefaultPort),
                GridX = m.GridX, // v2.6.7: absolute canonical cell — identical layout on every screen
                GridY = m.GridY,
            });
        }
        return views;
    }

    /// <summary>v2.6.7: my OWN canonical cell from the roster — the UI draws
    /// this machine's topology here (not at the lattice center) and the
    /// handoff geometry resolves directions relative to it. Null when I'm
    /// absent from the roster.</summary>
    public static (int X, int Y)? SelfCell(uint myId, List<SwarmMember> members)
    {
        foreach (SwarmMember m in members) if (m.Id == myId) return (m.GridX, m.GridY);
        return null;
    }

    /// <summary>True when the configured neighbors already match the desired
    /// roster view (membership + endpoint + cell). The convergence guard:
    /// adopt -> relink -> master rebroadcasts -> unchanged -> stop.</summary>
    public static bool Unchanged(List<NeighborConfig> current, List<NeighborConfig> desired)
    {
        List<NeighborConfig> conf = current.Where(n => n.IsConfigured).ToList();
        if (conf.Count != desired.Count) return false;
        foreach (NeighborConfig d in desired)
        {
            NeighborConfig? c = conf.FirstOrDefault(n => n.MachineId == d.MachineId);
            if (c == null) return false;
            if (!string.Equals(c.Host, d.Host, StringComparison.OrdinalIgnoreCase)) return false;
            if (c.Port != d.Port || c.GridX != d.GridX || c.GridY != d.GridY) return false;
        }
        return true;
    }

    private static string _cachedIp = "";
    private static DateTime _cachedIpAt = DateTime.MinValue;

    /// <summary>Best-effort first private IPv4 of this machine (the roster
    /// self-entry; peers use it as the dial target). Cached 60 s.</summary>
    public static string GetLocalIp()
    {
        if (_cachedIp.Length > 0 && (DateTime.UtcNow - _cachedIpAt).TotalSeconds < 60) return _cachedIp;
        string result = "";
        try
        {
            foreach (IPAddress a in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                if (a.AddressFamily != AddressFamily.InterNetwork) continue;
                byte[] b = a.GetAddressBytes();
                bool priv = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
                if (priv) { result = a.ToString(); break; }
            }
        }
        catch { /* keep empty — peers fall back to their own link knowledge */ }
        _cachedIp = result;
        _cachedIpAt = DateTime.UtcNow;
        return result;
    }
}