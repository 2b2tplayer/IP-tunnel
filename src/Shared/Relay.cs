using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Ip.Tunnel;

/// <summary>中继记录类型（TCP 长连接上的多路复用单元）。</summary>
public enum RelayType : byte
{
    Assign = 1,   // S->C，payload: [proto:1][port:2 BE]
    Data = 2,     // 双向 TCP 字节流
    Close = 3,    // [dir:1]，1=本端不再发送
    Ping = 4,
    Pong = 5,
    Ready = 6,    // C->S，目标已连接
    Reject = 7,   // C->S，目标连接失败
    Udp = 8,      // 双向 UDP 数据报（一条记录一个报文）
    Ip = 9,       // L3 模式：一个原始 IPv4 报文
    Mode = 10,    // 握手后第一条记录：1=L4 中继, 2=L3 透明隧道
}

/// <summary>
/// v2 中继协议：先做 PSK 握手，之后所有记录都用 AES-256-GCM 加密。
/// 传输层是一对 TCP 连接，天然可靠有序，因此不需要重放窗口。
/// </summary>
public static class Relay
{
    public const byte Version = 2;
    public const int NonceSize = 32;
    public const int MacSize = 16;
    public const int HelloSize = 4 + 1 + 3 + NonceSize + MacSize;  // 56
    public const int AckSize = 4 + 1 + 1 + 2 + NonceSize + MacSize; // 56
    public const int HeaderSize = 1 + 2 + 8;                        // type,len,seq
    public const int TagSize = 16;
    public const int MaxPayload = 65535;   // 单个 IPv4 报文最大 65535 字节，整包一条记录
    public const int MaxRecord = HeaderSize + MaxPayload + TagSize;

    public const int DefaultPort = 7000;   // TCP 隧道端口
    public const int AllPort = 7100;       // 全端口模式下 REDIRECT 的落地端口

    public const byte ModeL4 = 1;          // 反向 TCP 中继（无驱动）
    public const byte ModeL3 = 2;          // L3 透明隧道（真实来源 IP）

    public static ReadOnlySpan<byte> Magic => "IPT2"u8;

    // ---------------- 握手 ----------------

    public static byte[] BuildHello(byte[] psk, byte[] cnonce)
    {
        var b = new byte[HelloSize];
        Magic.CopyTo(b);
        b[4] = Version;
        Buffer.BlockCopy(cnonce, 0, b, 8, NonceSize);
        var mac = Crypto.Mac(psk, "ipt2-hello", cnonce);
        Buffer.BlockCopy(mac, 0, b, 8 + NonceSize, MacSize);
        return b;
    }

    public static byte[] BuildAck(byte[] psk, byte[] cnonce, byte[] snonce, byte status)
    {
        var b = new byte[AckSize];
        Magic.CopyTo(b);
        b[4] = Version;
        b[5] = status;
        Buffer.BlockCopy(snonce, 0, b, 8, NonceSize);
        var mac = Crypto.Mac(psk, "ipt2-ack", cnonce, snonce, new[] { status });
        Buffer.BlockCopy(mac, 0, b, 8 + NonceSize, MacSize);
        return b;
    }

    public static byte[] DeriveSid(byte[] psk, byte[] cnonce, byte[] snonce) =>
        Crypto.Mac(psk, "ipt2-sid", cnonce, snonce).AsSpan(0, 8).ToArray();

    public static bool ServerHandshake(Stream s, byte[] psk, out SessionKeys keys, out byte[] sid)
    {
        keys = null!;
        sid = Array.Empty<byte>();

        var hello = new byte[HelloSize];
        if (!ReadBytes(s, hello)) return false;
        if (!hello.AsSpan(0, 4).SequenceEqual(Magic) || hello[4] != Version) return false;

        var cnonce = hello.AsSpan(8, NonceSize).ToArray();
        var expect = Crypto.Mac(psk, "ipt2-hello", cnonce);
        if (!CryptographicOperations.FixedTimeEquals(
                hello.AsSpan(8 + NonceSize, MacSize), expect.AsSpan(0, MacSize)))
            return false;

        var snonce = Crypto.Random(NonceSize);
        var ack = BuildAck(psk, cnonce, snonce, 0);
        if (!WriteBytes(s, ack)) return false;

        sid = DeriveSid(psk, cnonce, snonce);
        keys = SessionKeys.DeriveServerSide(psk, cnonce, snonce);
        return true;
    }

    public static bool ClientHandshake(Stream s, byte[] psk, out SessionKeys keys, out byte[] sid)
    {
        keys = null!;
        sid = Array.Empty<byte>();

        var cnonce = Crypto.Random(NonceSize);
        if (!WriteBytes(s, BuildHello(psk, cnonce))) return false;

        var ack = new byte[AckSize];
        if (!ReadBytes(s, ack)) return false;
        if (!ack.AsSpan(0, 4).SequenceEqual(Magic) || ack[4] != Version) return false;
        if (ack[5] != 0) return false;

        var snonce = ack.AsSpan(8, NonceSize).ToArray();
        var expect = Crypto.Mac(psk, "ipt2-ack", cnonce, snonce, new[] { ack[5] });
        if (!CryptographicOperations.FixedTimeEquals(
                ack.AsSpan(8 + NonceSize, MacSize), expect.AsSpan(0, MacSize)))
            return false;

        sid = DeriveSid(psk, cnonce, snonce);
        keys = SessionKeys.Derive(psk, cnonce, snonce);
        return true;
    }

    // ---------------- 记录层 ----------------

    public static bool WriteRecord(Stream s, byte[] key, byte[] sid, ref ulong seq,
                                   RelayType type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload) return false;

        ulong n = ++seq;
        var rec = new byte[HeaderSize + payload.Length + TagSize];
        rec[0] = (byte)type;
        BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(1), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt64BigEndian(rec.AsSpan(3), n);

        var ct = rec.AsSpan(HeaderSize, payload.Length);
        var tag = rec.AsSpan(HeaderSize + payload.Length, TagSize);
        try
        {
            using var gcm = new AesGcm(key, TagSize);
            gcm.Encrypt(Crypto.Nonce(n), payload, ct, tag, Aad((byte)type, sid, n));
        }
        catch (CryptographicException) { return false; }

        return WriteBytes(s, rec);
    }

    public static bool ReadRecord(Stream s, byte[] key, byte[] sid, ref ulong seq,
                                  out RelayType type, out byte[] payload)
    {
        type = 0;
        payload = Array.Empty<byte>();

        Span<byte> h = stackalloc byte[HeaderSize];
        if (!ReadBytes(s, h)) return false;

        int len = BinaryPrimitives.ReadUInt16BigEndian(h.Slice(1, 2));
        ulong n = BinaryPrimitives.ReadUInt64BigEndian(h.Slice(3, 8));
        if (len > MaxPayload || n != seq + 1) return false;

        var body = new byte[len + TagSize];
        if (!ReadBytes(s, body)) return false;

        var plain = new byte[len];
        try
        {
            using var gcm = new AesGcm(key, TagSize);
            gcm.Decrypt(Crypto.Nonce(n), body.AsSpan(0, len), body.AsSpan(len, TagSize),
                        plain, Aad(h[0], sid, n));
        }
        catch (CryptographicException) { return false; }

        seq = n;
        type = (RelayType)h[0];
        payload = plain;
        return true;
    }

    private static byte[] Aad(byte type, byte[] sid, ulong seq)
    {
        var a = new byte[18];
        a[0] = Version;
        a[1] = type;
        Buffer.BlockCopy(sid, 0, a, 2, 8);
        BinaryPrimitives.WriteUInt64BigEndian(a.AsSpan(10), seq);
        return a;
    }

    public static bool ReadBytes(Stream s, Span<byte> buf)
    {
        try { s.ReadExactly(buf); return true; }
        catch (EndOfStreamException) { return false; }
        catch (IOException) { return false; }
        catch (SocketException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    public static bool WriteBytes(Stream s, ReadOnlySpan<byte> buf)
    {
        try { s.Write(buf); s.Flush(); return true; }
        catch (IOException) { return false; }
        catch (SocketException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    public static byte[] Packet(RelayType type, int port, byte proto)
    {
        var p = new byte[3];
        p[0] = proto;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(1), (ushort)port);
        return p;
    }
}