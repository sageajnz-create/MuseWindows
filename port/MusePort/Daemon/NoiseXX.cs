using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace MusePort.Daemon;

/// <summary>X25519 (RFC 7748) via BigInteger Montgomery ladder.</summary>
public static class X25519
{
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;

    private static BigInteger LE(byte[] b, bool maskTopBit)
    {
        var copy = (byte[])b.Clone();
        if (maskTopBit && copy.Length == 32) copy[31] &= 0x7f;
        var le = new byte[copy.Length + 1];
        Array.Copy(copy, le, copy.Length);
        return new BigInteger(le);
    }

    private static byte[] ToLE(BigInteger v)
    {
        var bytes = v.ToByteArray();
        var outb = new byte[32];
        Array.Copy(bytes, outb, Math.Min(32, bytes.Length));
        return outb;
    }

    public static byte[] ScalarMult(byte[] scalar32, byte[] u32)
    {
        var k = (byte[])scalar32.Clone();
        k[0] &= 248;
        k[31] &= 127;
        k[31] |= 64;
        var x1 = LE(u32, true);
        BigInteger x2 = 1, z2 = 0, x3 = x1, z3 = 1;
        var swap = 0;
        for (var t = 254; t >= 0; t--)
        {
            var bit = (k[t >> 3] >> (t & 7)) & 1;
            swap ^= bit;
            if (swap == 1) { (x2, x3) = (x3, x2); (z2, z3) = (z3, z2); }
            swap = bit;

            var a = (x2 + z2) % P;
            var aa = a * a % P;
            var b = (x2 - z2 + P) % P;
            var bb = b * b % P;
            var e = (aa - bb + P) % P;
            var c = (x3 + z3) % P;
            var d = (x3 - z3 + P) % P;
            var da = d * a % P;
            var cb = c * b % P;
            x3 = (da + cb) * (da + cb) % P;
            var dc = (da - cb + P) % P;
            z3 = x1 * dc % P * dc % P;
            x2 = aa * bb % P;
            z2 = e * (aa + 121665 * e) % P;
        }
        if (swap == 1) { (x2, x3) = (x3, x2); (z2, z3) = (z3, z2); }
        var result = x2 * BigInteger.ModPow(z2, P - 2, P) % P;
        return ToLE(result);
    }

    public static byte[] BasePoint(byte[] scalar32)
    {
        var u = new byte[32];
        u[0] = 9;
        return ScalarMult(scalar32, u);
    }

    public static bool SelfTest()
    {
        // RFC 7748 §6.1: Alice's private -> public.
        var priv = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        var expected = Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a");
        return BasePoint(priv).AsSpan().SequenceEqual(expected);
    }
}

/// <summary>AES-256-GCM cipher state with Noise nonce (12-byte BE counter).</summary>
public sealed class CipherState
{
    private AesGcm? _aes;
    private ulong _n;
    public bool HasKey => _aes is not null;

    public void InitializeKey(byte[] key)
    {
        _aes = new AesGcm(key, 16);
        _n = 0;
    }

    private static byte[] Nonce(ulong n)
    {
        var nonce = new byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), n);
        return nonce;
    }

    public byte[] Encrypt(byte[] ad, byte[] plaintext)
    {
        if (_aes is null) return plaintext;
        var nonce = Nonce(_n++);
        var ct = new byte[plaintext.Length];
        var tag = new byte[16];
        _aes.Encrypt(nonce, plaintext, ct, tag, ad);
        return ct.Concat(tag).ToArray();
    }

    public byte[] Decrypt(byte[] ad, byte[] ciphertext)
    {
        if (_aes is null) return ciphertext;
        var nonce = Nonce(_n++);
        if (ciphertext.Length < 16) throw new CryptographicException("ciphertext too short");
        var ct = ciphertext[..^16];
        var tag = ciphertext[^16..];
        var pt = new byte[ct.Length];
        _aes.Decrypt(nonce, ct, tag, pt, ad);
        return pt;
    }
}

/// <summary>Noise_XX_25519_AESGCM_SHA256 symmetric state + handshake (mirrors the bundle's Uqt/Wqt).</summary>
public sealed class NoiseXX
{
    private byte[] _ck = new byte[32];
    private byte[] _h = new byte[32];
    private bool _hasCipher;
    private CipherState _cipher = new();
    private byte[] _ephPriv = Array.Empty<byte>();
    private byte[]? _remoteStatic;
    private byte[]? _remoteEphemeral;

    private static byte[] Hmac(byte[] key, byte[] data)
    {
        using var h = new HMACSHA256(key);
        return h.ComputeHash(data);
    }

    private static (byte[], byte[]) Hkdf2(byte[] salt, byte[] ikm)
    {
        var prk = Hmac(salt, ikm);
        var o1 = Hmac(prk, new byte[] { 1 });
        var o2 = Hmac(prk, o1.Concat(new byte[] { 2 }).ToArray());
        return (o1, o2);
    }

    public void Initialize()
    {
        var name = Encoding.UTF8.GetBytes("Noise_XX_25519_AESGCM_SHA256");
        _h = new byte[32];
        Array.Copy(name, _h, Math.Min(32, name.Length));
        _ck = (byte[])_h.Clone();
        MixHash(Array.Empty<byte>());
        _hasCipher = false;
    }

    private void MixHash(byte[] data)
    {
        var buf = _h.Concat(data).ToArray();
        _h = SHA256.HashData(buf);
    }

    private void MixKey(byte[] ikm)
    {
        var (ck, tempK) = Hkdf2(_ck, ikm);
        _ck = ck;
        _cipher = new CipherState();
        _cipher.InitializeKey(tempK);
        _hasCipher = true;
    }

    private byte[] EncryptAndHash(byte[] pt)
    {
        var ct = _hasCipher ? _cipher.Encrypt(_h, pt) : pt;
        MixHash(ct);
        return ct;
    }

    private byte[] DecryptAndHash(byte[] ct)
    {
        var pt = _hasCipher ? _cipher.Decrypt(_h, ct) : ct;
        MixHash(ct);
        return pt;
    }

    public byte[] WriteMessage1(byte[] payload)
    {
        _ephPriv = RandomNumberGenerator.GetBytes(32);
        var pub = X25519.BasePoint(_ephPriv);
        MixHash(pub);
        var ct = EncryptAndHash(payload);
        return pub.Concat(ct).ToArray();
    }

    public byte[] ReadMessage2(byte[] msg)
    {
        if (msg.Length < 96) throw new CryptographicException($"NoiseXX message2 too short ({msg.Length} < 96)");
        _remoteEphemeral = msg[..32];
        MixHash(_remoteEphemeral);
        MixKey(X25519.ScalarMult(_ephPriv, _remoteEphemeral));
        _remoteStatic = DecryptAndHash(msg[32..80]);
        MixKey(X25519.ScalarMult(_ephPriv, _remoteStatic));
        return DecryptAndHash(msg[80..]);
    }

    public byte[] WriteMessage3(byte[] payload)
    {
        // Mirrors the bundle: a fresh keypair is generated for the static slot.
        var staticPriv = RandomNumberGenerator.GetBytes(32);
        var pub = X25519.BasePoint(staticPriv);
        var ct1 = EncryptAndHash(pub);
        MixKey(X25519.ScalarMult(staticPriv, _remoteEphemeral!));
        var ct2 = EncryptAndHash(payload);
        return ct1.Concat(ct2).ToArray();
    }

    public (CipherState Send, CipherState Recv) Split()
    {
        var (k1, k2) = Hkdf2(_ck, Array.Empty<byte>());
        var send = new CipherState(); send.InitializeKey(k1);
        var recv = new CipherState(); recv.InitializeKey(k2);
        return (send, recv);
    }

    public byte[] HandshakeHash() => (byte[])_h.Clone();
    public byte[]? RemoteStaticPublicKey() => _remoteStatic;
}
