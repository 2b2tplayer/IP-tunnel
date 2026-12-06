using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ip.Tunnel.Server;

/// <summary>Linux TUN 设备（IFF_TUN | IFF_NO_PI），一个报文一次读写。</summary>
internal sealed class TunDevice : IDisposable
{
    private const int TUNSETIFF = 0x400454ca;
    private const short IFF_TUN = 0x0001;
    private const short IFF_NO_PI = 0x1000;
    private const int EINTR = 4;

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, nuint request, byte[] arg);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, byte[] buf, nuint count);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, byte[] buf, nuint count);

    private readonly SafeFileHandle _handle;
    private readonly int _fd;
    private bool _disposed;

    public string Name { get; }

    private TunDevice(SafeFileHandle handle, int fd, string name)
    {
        _handle = handle;
        _fd = fd;
        Name = name;
    }

    public static TunDevice Open(string name)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("TUN 仅支持 Linux");
        if (name.Length is 0 or > 15)
            throw new ArgumentException("TUN 名称长度必须在 1~15 之间");
        if (!File.Exists("/dev/net/tun"))
            throw new IOException("/dev/net/tun 不存在：请在服务器加载 tun 模块（modprobe tun）");

        var handle = File.OpenHandle("/dev/net/tun", FileMode.Open, FileAccess.ReadWrite);
        try
        {
            var req = new byte[40];
            var nameBytes = System.Text.Encoding.ASCII.GetBytes(name);
            Buffer.BlockCopy(nameBytes, 0, req, 0, nameBytes.Length);
            short flags = IFF_TUN | IFF_NO_PI;
            req[16] = (byte)(flags & 0xff);
            req[17] = (byte)((flags >> 8) & 0xff);

            int fd = (int)handle.DangerousGetHandle();
            if (ioctl(fd, TUNSETIFF, req) < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                throw new IOException("TUNSETIFF 失败，错误码 " + err + "（需要 root）");
            }
            return new TunDevice(handle, fd, name);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>阻塞读取一个 IP 报文；设备关闭返回 0。</summary>
    public int Read(byte[] buffer)
    {
        while (!_disposed)
        {
            nint n = read(_fd, buffer, (nuint)buffer.Length);
            if (n > 0) return (int)n;
            if (n == 0) return 0;
            if (Marshal.GetLastPInvokeError() == EINTR) continue;
            return -1;
        }
        return 0;
    }

    /// <summary>写入一个 IP 报文（完整写入或抛出异常）。</summary>
    public void Write(ReadOnlySpan<byte> packet)
    {
        var buf = packet.ToArray();
        int off = 0;
        while (off < buf.Length)
        {
            nint n = write(_fd, off == 0 ? buf : buf[off..], (nuint)(buf.Length - off));
            if (n <= 0)
            {
                if (n < 0 && Marshal.GetLastPInvokeError() == EINTR) continue;
                throw new IOException("写入 TUN 失败");
            }
            off += (int)n;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _handle.Dispose();
    }
}
