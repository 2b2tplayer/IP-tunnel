using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ip.Tunnel;

/// <summary>每方向独立的会话密钥（AES-256-GCM），避免 nonce 在两方向复用。</summary>
public sealed class SessionKeys
{
    public required byte[] SendKey { get; init; }
    public required byte[] RecvKey { get; init; }

    public static SessionKeys Derive(byte[] psk, byte[] cnonce, byte[] snonce)
    {
        var seed = new byte[cnonce.Length + snonce.Length];
        Buffer.BlockCopy(cnonce, 0, seed, 0, cnonce.Length);
        Buffer.BlockCopy(snonce, 0, seed, cnonce.Length, snonce.Length);
        return new SessionKeys
        {
            SendKey = Hmac(psk, "ip-tunnel-c2s-v1", seed),
            RecvKey = Hmac(psk, "ip-tunnel-s2c-v1", seed),
        };
    }

    public static SessionKeys DeriveServerSide(byte[] psk, byte[] cnonce, byte[] snonce)
    {
        var k = Derive(psk, cnonce, snonce);
        return new SessionKeys { SendKey = k.RecvKey, RecvKey = k.SendKey };
    }

    private static byte[] Hmac(byte[] key, string label, byte[] data)
    {
        using var h = new HMACSHA256(key);
        h.TransformBlock(System.Text.Encoding.ASCII.GetBytes(label), 0, label.Length, null, 0);
        h.TransformFinalBlock(data, 0, data.Length);
        return h.Hash!;
    }
}

public static class Crypto
{
    /// <summary>12 字节 GCM nonce：前 4 字节为 0，后 8 字节为记录序号（大端）。</summary>
    public static byte[] Nonce(ulong seq)
    {
        var n = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(n.AsSpan(4), seq);
        return n;
    }

    /// <summary>HMAC-SHA256(psk, label || part0 || part1 || ...)。</summary>
    public static byte[] Mac(byte[] psk, string label, params byte[][] parts)
    {
        using var h = new HMACSHA256(psk);
        var lb = System.Text.Encoding.ASCII.GetBytes(label);
        h.TransformBlock(lb, 0, lb.Length, null, 0);
        for (int i = 0; i < parts.Length; i++)
        {
            bool last = i == parts.Length - 1;
            if (last) h.TransformFinalBlock(parts[i], 0, parts[i].Length);
            else h.TransformBlock(parts[i], 0, parts[i].Length, null, 0);
        }
        return h.Hash!;
    }

    public static byte[] Random(int n)
    {
        var b = new byte[n];
        RandomNumberGenerator.Fill(b);
        return b;
    }
}
