using System.Buffers.Binary;
using System.Text;

namespace OpenBorders.Protocol;

/// <summary>
/// One wire message: a fixed 24-byte header plus a type-specific payload.
/// All integers are little-endian. The header is bound into the AES-GCM AAD,
/// so type/seq/src/des cannot be tampered with without breaking decryption.
///
///   offset  size  field
///   0       2     type (PacketType)
///   2       2     flags
///   4       4     seq   (sender-monotonic, for dedup/ordering)
///   8       4     src   (machine id)
///   12      4     des   (machine id, or MachineIds.All)
///   16      8     timestampMs (unix epoch ms, best effort)
///   24      ...   payload
/// </summary>
public sealed class Packet
{
    public const int HeaderSize = 24;
    /// <summary>Wire protocol version. v2 adds Topology/KeyRotation/KeyAck,
    /// the FocusGrant monitor index, and LAN pairing (out-of-band UDP).
    /// v1 peers are rejected with VersionMismatch — upgrade the whole grid
    /// at once (see docs/PROTOCOL.md §Versioning).</summary>
    public const ushort ProtocolVersion = 2;
    public const int MaxPayloadSize = 4 * 1024 * 1024; // 4 MiB cap on any packet

    public PacketType Type;
    public ushort Flags;
    public uint Seq;
    public uint Src;
    public uint Des;
    public ulong TimestampMs;

    // ---- payload fields (only the ones for Type are meaningful) ----
    public uint PEvent;          // InputMouse: MouseEvents flags
    public int PA;               // InputMouse: x-norm / dx ; FocusGrant: landing ratioX
    public int PB;               // InputMouse: y-norm / dy ; FocusGrant: landing ratioY
    public int PData;            // InputMouse: wheel delta / xbutton ; FocusAck/OwnerAll: flag
    public ushort VK;            // InputKey
    public ushort Scan;          // InputKey
    public byte KeyFlags;        // InputKey: 1=up 2=extended 4=unicode
    public uint UnicodeChar;     // InputKey
    public uint OwnerId;         // FocusAck / OwnerTook / OwnerAll: machine id or All
    public ulong UptimeMs;       // Heartbeat
    public byte StateFlags;      // Heartbeat
    public uint CbFormat;        // Clipboard*: 1=text 2=image
    public ulong CbSize;         // Clipboard*
    public ulong CbHash;         // Clipboard*: low 64 bits of SHA-256 of content
    public uint ChunkIndex;      // ClipboardData
    public uint TotalChunks;     // ClipboardData
    public byte[]? Chunk;        // ClipboardData payload bytes
    public uint HelloVersion;    // Hello/HelloAck/Error
    public uint HelloMachineId;  // Hello/HelloAck
    public ulong Nonce;          // Hello/HelloAck (key-proof nonce)
    public string Name = "";     // Hello/HelloAck: machine name (max 31 chars)
    public uint ErrorCode;       // Error
    public byte[]? TopoBlob;     // Topology: encoded monitor layout (see MonitorTopology)
    public byte[]? KeyBytes;     // KeyRotation: UTF-8 security key
    public byte[]? CredBytes;    // AgentCred: UTF-8 agent token (brain mode, v2.4)
    public byte[]? RosterBytes;  // SwarmRoster: opaque roster payload (v2.6)

    public static Packet Create(PacketType type, uint src, uint des) => new()
    {
        Type = type,
        Src = src,
        Des = des,
        TimestampMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    // ---- serialization ----

    public byte[] Serialize()
    {
        byte[] payload = BuildPayload();
        int total = HeaderSize + payload.Length;
        if (total > HeaderSize + MaxPayloadSize) throw new InvalidOperationException("packet too large");
        byte[] buf = new byte[total];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0), (ushort)Type);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2), Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), Src);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), Des);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16), TimestampMs);
        payload.CopyTo(buf, HeaderSize);
        return buf;
    }

    private byte[] BuildPayload()
    {
        switch (Type)
        {
            case PacketType.InputMouse:
            {
                byte[] b = new byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), PEvent);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), PA);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), PB);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12), PData);
                return b;
            }
            case PacketType.InputKey:
            {
                byte[] b = new byte[12];
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0), VK);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), Scan);
                b[4] = KeyFlags;
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), UnicodeChar);
                return b;
            }
            case PacketType.FocusGrant:
            {
                // v2: 12 bytes — PA/PB landing ratios + PData monitor index
                // (index into the RECEIVER's published topology; -1 = legacy
                // virtual-desktop mapping).
                byte[] b = new byte[12];
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(0), PA);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), PB);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), PData);
                return b;
            }
            case PacketType.FocusAck:
            {
                byte[] b = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), OwnerId);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), unchecked((uint)PData));
                return b;
            }
            case PacketType.OwnerTook:
            {
                byte[] b = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(b, OwnerId);
                return b;
            }
            case PacketType.OwnerAll:
            {
                byte[] b = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), OwnerId);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), unchecked((uint)PData));
                return b;
            }
            case PacketType.Heartbeat:
            {
                byte[] b = new byte[13];
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), HelloMachineId);
                BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(4), UptimeMs);
                b[12] = StateFlags;
                return b;
            }
            case PacketType.ClipboardAnnounce:
            case PacketType.ClipboardRequest:
            {
                byte[] b = new byte[20];
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), CbFormat);
                BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(4), CbSize);
                BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(12), CbHash);
                return b;
            }
            case PacketType.ClipboardData:
            {
                byte[] chunk = Chunk ?? Array.Empty<byte>();
                byte[] b = new byte[28 + chunk.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), CbFormat);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), ChunkIndex);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), TotalChunks);
                BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(12), CbSize);
                BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(20), CbHash);
                chunk.CopyTo(b, 28);
                return b;
            }
            case PacketType.ClipboardEnd:
            {
                byte[] b = new byte[13];
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), CbFormat);
                BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(4), CbHash);
                b[12] = (byte)(PData != 0 ? 1 : 0);
                return b;
            }
            case PacketType.Hello:
            case PacketType.HelloAck:
            {
                byte[] nameBytes = Encoding.UTF8.GetBytes(Name ?? "");
                if (nameBytes.Length > 31) Array.Resize(ref nameBytes, 31);
                byte[] b = new byte[48];
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), HelloVersion);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), HelloMachineId);
                BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), Nonce);
                nameBytes.CopyTo(b, 16);
                return b;
            }
            case PacketType.Error:
            {
                byte[] b = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(b, ErrorCode);
                return b;
            }
            case PacketType.Topology:
                return TopoBlob ?? Array.Empty<byte>();
            case PacketType.KeyRotation:
            {
                byte[] key = KeyBytes ?? Array.Empty<byte>();
                byte[] b = new byte[4 + key.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)key.Length);
                key.CopyTo(b, 4);
                return b;
            }
            case PacketType.FocusLock:
            {
                // v2.1: 4 bytes — target machine id (0 = unlock). WITHOUT
                // this case the payload silently serializes empty and every
                // peer parses PData=0 = "unlock" (self-test step 16 caught it).
                byte[] b = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(b, unchecked((uint)PData));
                return b;
            }
            case PacketType.AgentCred:
            {
                // v2.4: [u32 agentPort][u16 tokenLen][token utf8] — brain mode.
                byte[] tok = CredBytes ?? Array.Empty<byte>();
                int tlen = Math.Min(tok.Length, ushort.MaxValue);
                byte[] b = new byte[6 + tlen];
                BinaryPrimitives.WriteUInt32LittleEndian(b, unchecked((uint)PData));
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), (ushort)tlen);
                tok.AsSpan(0, tlen).CopyTo(b.AsSpan(6));
                return b;
            }
            case PacketType.SwarmRoster:
                // v2.6: opaque roster payload (SwarmRosterCodec.Build output).
                return RosterBytes ?? Array.Empty<byte>();
            default:
                return Array.Empty<byte>(); // Bye, KeyAck and unknown: no payload
        }
    }

    /// <summary>Parse a full plaintext packet (header + payload).</summary>
    public static Packet Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize) throw new InvalidDataException("packet truncated");
        Packet p = new()
        {
            Type = (PacketType)BinaryPrimitives.ReadUInt16LittleEndian(data[..2]),
            Flags = BinaryPrimitives.ReadUInt16LittleEndian(data[2..4]),
            Seq = BinaryPrimitives.ReadUInt32LittleEndian(data[4..8]),
            Src = BinaryPrimitives.ReadUInt32LittleEndian(data[8..12]),
            Des = BinaryPrimitives.ReadUInt32LittleEndian(data[12..16]),
            TimestampMs = BinaryPrimitives.ReadUInt64LittleEndian(data[16..24]),
        };
        ReadOnlySpan<byte> payload = data[HeaderSize..];
        switch (p.Type)
        {
            case PacketType.InputMouse when payload.Length >= 16:
                p.PEvent = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                p.PA = BinaryPrimitives.ReadInt32LittleEndian(payload[4..8]);
                p.PB = BinaryPrimitives.ReadInt32LittleEndian(payload[8..12]);
                p.PData = BinaryPrimitives.ReadInt32LittleEndian(payload[12..16]);
                break;
            case PacketType.InputKey when payload.Length >= 12:
                p.VK = BinaryPrimitives.ReadUInt16LittleEndian(payload[..2]);
                p.Scan = BinaryPrimitives.ReadUInt16LittleEndian(payload[2..4]);
                p.KeyFlags = payload[4];
                p.UnicodeChar = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..12]);
                break;
            case PacketType.FocusGrant when payload.Length >= 8:
                p.PA = BinaryPrimitives.ReadInt32LittleEndian(payload[..4]);
                p.PB = BinaryPrimitives.ReadInt32LittleEndian(payload[4..8]);
                if (payload.Length >= 12)
                    p.PData = BinaryPrimitives.ReadInt32LittleEndian(payload[8..12]);
                break;
            case PacketType.FocusAck when payload.Length >= 8:
                p.OwnerId = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                p.PData = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
                break;
            case PacketType.OwnerTook when payload.Length >= 4:
                p.OwnerId = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                break;
            case PacketType.OwnerAll when payload.Length >= 8:
                p.OwnerId = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                p.PData = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
                break;
            case PacketType.Heartbeat when payload.Length >= 13:
                p.HelloMachineId = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                p.UptimeMs = BinaryPrimitives.ReadUInt64LittleEndian(payload[4..12]);
                p.StateFlags = payload[12];
                break;
            case PacketType.ClipboardAnnounce or PacketType.ClipboardRequest when payload.Length >= 20:
                p.CbFormat = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                p.CbSize = BinaryPrimitives.ReadUInt64LittleEndian(payload[4..12]);
                p.CbHash = BinaryPrimitives.ReadUInt64LittleEndian(payload[12..20]);
                break;
            case PacketType.ClipboardData when payload.Length >= 28:
                p.CbFormat = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                p.ChunkIndex = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
                p.TotalChunks = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..12]);
                p.CbSize = BinaryPrimitives.ReadUInt64LittleEndian(payload[12..20]);
                p.CbHash = BinaryPrimitives.ReadUInt64LittleEndian(payload[20..28]);
                p.Chunk = payload[28..].ToArray();
                break;
            case PacketType.ClipboardEnd when payload.Length >= 13:
                p.CbFormat = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                p.CbHash = BinaryPrimitives.ReadUInt64LittleEndian(payload[4..12]);
                p.PData = payload[12];
                break;
            case PacketType.Hello or PacketType.HelloAck when payload.Length >= 48:
                p.HelloVersion = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                p.HelloMachineId = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
                p.Nonce = BinaryPrimitives.ReadUInt64LittleEndian(payload[8..16]);
                int nameLen = payload.Slice(16, 31).IndexOf((byte)0);
                if (nameLen < 0) nameLen = 31;
                p.Name = Encoding.UTF8.GetString(payload.Slice(16, nameLen));
                break;
            case PacketType.Error when payload.Length >= 4:
                p.ErrorCode = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                break;
            case PacketType.Topology when payload.Length >= 4:
                p.TopoBlob = payload.ToArray();
                break;
            case PacketType.KeyRotation when payload.Length >= 4:
            {
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                if (len > 0 && payload.Length >= 4 + len)
                    p.KeyBytes = payload.Slice(4, (int)len).ToArray();
                break;
            }
            case PacketType.FocusLock when payload.Length >= 4:
                p.PData = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                break;
            case PacketType.AgentCred when payload.Length >= 6:
            {
                // v2.4: [u32 agentPort][u16 tokenLen][token utf8]
                p.PData = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                int tlen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2));
                if (tlen > 0 && payload.Length >= 6 + tlen)
                    p.CredBytes = payload.Slice(6, tlen).ToArray();
                break;
            }
            case PacketType.SwarmRoster when payload.Length > 0:
                // v2.6: opaque roster payload - SwarmRosterCodec.Parse validates.
                p.RosterBytes = payload.ToArray();
                break;
        }
        return p;
    }

    public override string ToString() =>
        $"{Type} seq={Seq} src={Src} des={Des}";
}

/// <summary>
/// InputMouse event codes. Deliberately independent of Win32 MOUSEEVENTF_*
/// values (the original MWB reused WM_MOUSE* ids on the wire; we keep ours
/// clean and map at the edges — see Input/Injector.cs).
/// </summary>
[Flags]
public enum MouseEvents : uint
{
    None = 0,
    Move = 1,
    LeftDown = 2,
    LeftUp = 4,
    RightDown = 8,
    RightUp = 16,
    MiddleDown = 32,
    MiddleUp = 64,
    Wheel = 128,
    XDown = 256,
    XUp = 512,
    Absolute = 0x8000, // PA/PB are normalized 0..65535 coords
    Relative = 0x10000, // PA/PB are pixel deltas
}

public static class ClipboardFormats
{
    public const uint Text = 1;
    public const uint Image = 2;
}

public static class ErrorCodes
{
    public const uint BadKey = 1;          // decryption/auth failed: keys differ
    public const uint VersionMismatch = 2; // protocol versions differ
    public const uint IdConflict = 3;      // two machines claim the same id
    public const uint Busy = 4;            // focus refused: machine is busy
}