using System.Buffers.Binary;
using System.Net.Sockets;
using OpenBorders.Protocol;

namespace OpenBorders.Net;

/// <summary>
/// One TCP connection to one peer machine: length-prefixed AES-GCM frames,
/// Hello/HelloAck handshake, background send/receive.
///
/// Framing on the wire:  [u32 BE payload length][encrypted bytes]
/// Encrypted bytes:      [nonce 12][ciphertext][tag 16]
/// The packet header is INSIDE the ciphertext, so the GCM tag authenticates it.
/// A failed decryption therefore means "wrong shared key" (or tampering) and
/// kills the link — the same trust model as the original's key-proof
/// handshake, minus the random-echo round trip (GCM does the proving).
///
/// Connection direction rule (prevents duplicate links between a pair):
/// the machine with the LOWER machine id dials outbound; the higher-id machine
/// only listens and accepts. Mesh owns lifecycle/reconnect; PeerLink is dumb.
/// </summary>
public sealed class PeerLink : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly CryptoSession _crypto;
    private readonly object _sendLock = new();
    private readonly Thread _recvThread;
    private readonly uint _myMachineId;
    private readonly string _myName;
    private readonly uint _expectedPeerId; // 0 = accept any (listener side)
    private volatile bool _disposed;
    private uint _sendSeq;

    public uint PeerMachineId { get; private set; }
    public string PeerName { get; private set; } = "";
    public string RemoteEndpoint { get; }
    public bool IsReady { get; private set; }
    public DateTime LastRecvUtc { get; private set; } = DateTime.UtcNow;
    public DateTime LastSendUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>Raised on the receive thread with a fully decrypted packet.</summary>
    public event Action<Packet>? PacketReceived;
    /// <summary>Raised once when the handshake completes.</summary>
    public event Action? HandshakeCompleted;
    /// <summary>Raised when the link dies (network error, bad key, peer gone).</summary>
    public event Action<string>? LinkFailed;

    private PeerLink(TcpClient tcp, CryptoSession crypto, uint myMachineId, string myName, uint expectedPeerId)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _crypto = crypto;
        _myMachineId = myMachineId;
        _myName = myName;
        _expectedPeerId = expectedPeerId;
        RemoteEndpoint = tcp.Client?.RemoteEndPoint?.ToString() ?? "?";
        _recvThread = new Thread(ReceiveLoop) { IsBackground = true, Name = $"PeerLink-{RemoteEndpoint}" };
    }

    /// <summary>Dial a peer (outbound side of the lower-id rule).</summary>
    public static PeerLink? Connect(string host, int port, CryptoSession crypto,
        uint myMachineId, string myName, uint expectedPeerId, TimeSpan timeout)
    {
        try
        {
            TcpClient tcp = new() { NoDelay = true };
            IAsyncResult ar = tcp.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeout))
            {
                tcp.Close();
                return null;
            }
            tcp.EndConnect(ar);
            PeerLink link = new(tcp, crypto, myMachineId, myName, expectedPeerId);
            link.SendHello();
            link._recvThread.Start();
            return link;
        }
        catch (SocketException) { return null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Wrap an accepted inbound connection (listener side).</summary>
    public static PeerLink FromAccepted(TcpClient tcp, CryptoSession crypto,
        uint myMachineId, string myName)
    {
        PeerLink link = new(tcp, crypto, myMachineId, myName, expectedPeerId: 0);
        link._recvThread.Start();
        return link;
    }

    private void SendHello()
    {
        Packet hello = Packet.Create(PacketType.Hello, _myMachineId, MachineIds.None);
        hello.HelloVersion = Packet.ProtocolVersion;
        hello.HelloMachineId = _myMachineId;
        hello.Nonce = (ulong)Random.Shared.NextInt64();
        hello.Name = _myName;
        SendRaw(hello);
    }

    private void ReceiveLoop()
    {
        try
        {
            while (!_disposed && _tcp.Connected)
            {
                byte[] lenBuf = new byte[4];
                if (!ReadExactly(lenBuf)) break;
                uint len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
                if (len == 0 || len > Packet.MaxPayloadSize + 128) { Fail("frame size out of range"); break; }

                byte[] enc = new byte[len];
                if (!ReadExactly(enc)) break;
                LastRecvUtc = DateTime.UtcNow;

                byte[]? plain = _crypto.Decrypt(enc, Span<byte>.Empty);
                if (plain == null)
                {
                    Fail("decryption failed — the security keys differ between machines");
                    break;
                }

                Packet p;
                try { p = Packet.Parse(plain); }
                catch (InvalidDataException) { continue; }

                HandlePacket(p);
            }
        }
        catch (IOException) { /* peer closed or network dropped */ }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { Fail(ex.Message); }
        finally
        {
            if (!_disposed) LinkFailed?.Invoke("connection closed");
        }
    }

    private void HandlePacket(Packet p)
    {
        switch (p.Type)
        {
            case PacketType.Hello:
                if (p.HelloVersion != Packet.ProtocolVersion)
                {
                    SendError(ErrorCodes.VersionMismatch);
                    Fail("protocol version mismatch");
                    return;
                }
                PeerMachineId = p.HelloMachineId;
                PeerName = p.Name;
                // Listener side: answer the dialer's Hello with an ack.
                Packet ack = Packet.Create(PacketType.HelloAck, _myMachineId, PeerMachineId);
                ack.HelloVersion = Packet.ProtocolVersion;
                ack.HelloMachineId = _myMachineId;
                ack.Nonce = p.Nonce;
                ack.Name = _myName;
                SendRaw(ack);
                MarkReady();
                break;

            case PacketType.HelloAck:
                if (_expectedPeerId != 0 && p.HelloMachineId != _expectedPeerId)
                {
                    Fail($"peer identity mismatch: expected machine {_expectedPeerId}, got {p.HelloMachineId}");
                    return;
                }
                PeerMachineId = p.HelloMachineId;
                PeerName = p.Name;
                MarkReady();
                break;

            case PacketType.Error:
                Fail($"peer reported error code {p.ErrorCode}");
                break;

            default:
                PacketReceived?.Invoke(p);
                break;
        }
    }

    private void MarkReady()
    {
        if (!IsReady)
        {
            IsReady = true;
            HandshakeCompleted?.Invoke();
        }
    }

    private void SendError(uint code)
    {
        Packet err = Packet.Create(PacketType.Error, _myMachineId, MachineIds.None);
        err.ErrorCode = code;
        try { SendRaw(err); } catch { /* best effort */ }
    }

    /// <summary>Send an application packet (serialized, encrypted, framed).</summary>
    public void SendPacket(Packet p)
    {
        p.Src = _myMachineId;
        p.Seq = ++_sendSeq;
        SendRaw(p);
    }

    private void SendRaw(Packet p)
    {
        p.Src = _myMachineId;
        byte[] plain = p.Serialize();
        byte[] enc = _crypto.Encrypt(plain, Span<byte>.Empty);
        byte[] frame = new byte[4 + enc.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)enc.Length);
        enc.CopyTo(frame, 4);
        lock (_sendLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PeerLink));
            _stream.Write(frame, 0, frame.Length);
            _stream.Flush();
        }
        LastSendUtc = DateTime.UtcNow;
    }

    private bool ReadExactly(byte[] buffer)
    {
        int off = 0;
        while (off < buffer.Length)
        {
            int n;
            try { n = _stream.Read(buffer, off, buffer.Length - off); }
            catch (Exception) when (_disposed) { return false; }
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }

    private void Fail(string reason)
    {
        if (_disposed) return;
        LinkFailed?.Invoke(reason);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream.Close(); } catch { }
        try { _tcp.Close(); } catch { }
    }
}