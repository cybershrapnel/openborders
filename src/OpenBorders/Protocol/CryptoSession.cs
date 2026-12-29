using System.Security.Cryptography;
using System.Text;

namespace OpenBorders.Protocol;

/// <summary>
/// Encryption for the wire protocol.
///
/// Scheme (documented in docs/PROTOCOL.md):
///   key  = PBKDF2-HMAC-SHA256(passphrase, salt, 150_000) -> 32 bytes
///   per packet: AES-256-GCM. Nonce = 4-byte random per-link prefix ++
///   8-byte per-link send counter (never reused, no birthday bounds).
///   The 24-byte packet header is GCM AAD, so header fields are authenticated.
///   The full 12-byte nonce travels with each packet, so the receiver keeps
///   no counter state of its own.
///
/// This replaces the original MWB's scheme (AES-256-CBC with zero padding,
/// PBKDF2-50k, and a FIXED IV derived from a constant string — see
/// docs/RE-FINDINGS.md). Ours is authenticated (tamper-evident) and avoids
/// the fixed-IV weakness; the shared passphrase remains the trust root,
/// exactly like the original's "security key".
/// </summary>
public sealed class CryptoSession
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    private const string Salt = "OpenBorders.v1.key-derivation";
    private const int Iterations = 150_000;

    private readonly byte[] _prefix = RandomNumberGenerator.GetBytes(4);
    private readonly AesGcm _aes;
    private ulong _sendCounter;
    private readonly object _lock = new();

    /// <summary>Derive the shared 256-bit key from the user's passphrase.</summary>
    public static byte[] DeriveKey(string passphrase)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
            throw new ArgumentException("passphrase required", nameof(passphrase));
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            Encoding.UTF8.GetBytes(Salt),
            Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
    }

    public CryptoSession(byte[] key)
    {
        if (key.Length != KeySize) throw new ArgumentException("key must be 32 bytes");
        _aes = new AesGcm(key, TagSize);
    }

    /// <summary>Encrypt a plaintext packet. Output = nonce(12) + ciphertext + tag(16).</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        lock (_lock)
        {
            byte[] nonce = NextNonce();
            byte[] ct = new byte[plaintext.Length];
            byte[] tag = new byte[TagSize];
            _aes.Encrypt(nonce, plaintext, ct, tag, aad);
            byte[] outBuf = new byte[NonceSize + ct.Length + TagSize];
            nonce.CopyTo(outBuf, 0);
            ct.CopyTo(outBuf, NonceSize);
            tag.CopyTo(outBuf, NonceSize + ct.Length);
            return outBuf;
        }
    }

    /// <summary>Decrypt and authenticate. Returns plaintext, or null if the
    /// tag does not verify (wrong key, tampering, or desync — the link must
    /// be torn down in that case, exactly like the original's invalid-key path).</summary>
    public byte[]? Decrypt(ReadOnlySpan<byte> input, ReadOnlySpan<byte> aad)
    {
        if (input.Length < NonceSize + TagSize) return null;
        ReadOnlySpan<byte> nonce = input[..NonceSize];
        int ctLen = input.Length - NonceSize - TagSize;
        ReadOnlySpan<byte> ct = input.Slice(NonceSize, ctLen);
        ReadOnlySpan<byte> tag = input.Slice(NonceSize + ctLen, TagSize);
        byte[] pt = new byte[ctLen];
        try
        {
            _aes.Decrypt(nonce, ct, tag, pt, aad);
            return pt;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private byte[] NextNonce()
    {
        byte[] nonce = new byte[NonceSize];
        _prefix.CopyTo(nonce, 0);
        ulong c = _sendCounter++;
        for (int i = 0; i < 8; i++)
            nonce[4 + i] = (byte)(c >> (56 - 8 * i));
        return nonce;
    }
}