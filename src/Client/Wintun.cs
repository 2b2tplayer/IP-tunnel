using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace Ip.Tunnel.Client;

/// <summary>Wintun 虚拟网卡（L3/TUN 驱动）+ 会话读写。</summary>
internal sealed class WintunAdapter : IDisposable
{
    private const string Dll = "wintun.dll";
    private const uint RingCapacity = 0x400000; // 4 MiB（与 NoFRP 一致，抗突发）

    [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WintunCreateAdapter(string name, string tunnelType, IntPtr requestedGuid);

    [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WintunOpenAdapter(string name, string tunnelType);

    [DllImport(Dll, SetLastError = true)]
    private static extern void WintunCloseAdapter(IntPtr adapter);

    [DllImport(Dll, SetLastError = true)]
    private static extern IntPtr WintunStartSession(IntPtr adapter, uint capacity);

    [DllImport(Dll)]
    private static extern void WintunEndSession(IntPtr session);

    [DllImport(Dll)]
    private static extern IntPtr WintunGetReadWaitEvent(IntPtr session);

    [DllImport(Dll)]
    private static extern IntPtr WintunReceivePacket(IntPtr session, out uint packetSize);

    [DllImport(Dll)]
    private static extern void WintunReleaseReceivePacket(IntPtr session, IntPtr packet);

    [DllImport(Dll)]
    private static extern IntPtr WintunAllocateSendPacket(IntPtr session, uint packetSize);

    [DllImport(Dll)]
    private static extern void WintunSendPacket(IntPtr session, IntPtr packet);

    [DllImport("kernel32", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    private IntPtr _adapter;
    private IntPtr _session;
    private IntPtr _readEvent;
    private bool _disposed;

    public string Name { get; }

    private WintunAdapter(IntPtr adapter, string name)
    {
        _adapter = adapter;
        Name = name;
    }

    public static WintunAdapter OpenOrCreate(string name, string tunnelType)
    {
        IntPtr h = WintunOpenAdapter(name, tunnelType);
        if (h == IntPtr.Zero)
        {
            h = WintunCreateAdapter(name, tunnelType, IntPtr.Zero);
            if (h == IntPtr.Zero)
            {
                int err = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException(err == 5
                    ? "创建虚拟网卡被拒绝，请右键以管理员身份运行"
                    : err == 183
                        ? "已存在名为 IP 的虚拟网卡，请先在设备管理器中卸载它再重试"
                        : "创建虚拟网卡失败，Win32 错误码 " + err);
            }
        }
        return new WintunAdapter(h, name);
    }

    /// <summary>
    /// 配置网卡地址（不设网关，避免生成默认路由）、MTU，并关闭 IPv6 绑定。
    /// Wintun 新建网卡的默认 MTU 是 65535，设置失败会让 Windows 发出超大报文，
    /// 因此这里必须回读校验。
    /// </summary>
    public int Configure(string ip, string mask, int mtu)
    {
        Run("netsh", "interface", "ipv4", "set", "address", "name=" + Name,
            "source=static", "address=" + ip, "mask=" + mask);
        Run("netsh", "interface", "ipv4", "set", "subinterface", Name,
            "mtu=" + mtu, "store=active");
        Run("netsh", "interface", "ipv4", "set", "subinterface", Name,
            "mtu=" + mtu, "store=persistent");

        // 只跑 IPv4，避免 Windows 把 IPv6 报文灌进隧道（服务端 TUN 只有 IPv4）
        Run("powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command",
            "try { Disable-NetAdapterBinding -Name '" + Name + "' -ComponentID ms_tcpip6 -ErrorAction Stop } catch { }");

        int actual = GetMtu();
        if (actual != mtu)
        {
            Run("powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command",
                "try { Set-NetIPInterface -InterfaceAlias '" + Name + "' -AddressFamily IPv4 -NlMtu " + mtu + " -ErrorAction Stop } catch { exit 1 }");
            Thread.Sleep(300);
            actual = GetMtu();
        }

        // 让 Windows 防火墙把这块网卡当作专用网络（否则入站连接会被 Public 配置拦截）
        for (int i = 0; i < 3; i++)
        {
            Run("powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command",
                "try { Set-NetConnectionProfile -InterfaceAlias '" + Name + "' -NetworkCategory Private -ErrorAction Stop } catch { exit 1 }");
            Thread.Sleep(1000);
        }

        // 隧道网卡只接收经 PSK 认证的服务端报文，这里对该网卡放行入站，
        // 避免 RDP/IIS 等自带规则在“公用网络”配置下被静默丢弃。
        Run("powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command",
            "try { Remove-NetFirewallRule -DisplayName 'iptunnel-IP-In' -ErrorAction SilentlyContinue; " +
            "New-NetFirewallRule -DisplayName 'iptunnel-IP-In' -Direction Inbound -Action Allow " +
            "-InterfaceAlias '" + Name + "' -Profile Any -ErrorAction Stop | Out-Null } catch { exit 1 }");

        return actual;
    }

    /// <summary>读取网卡实际 MTU（读不到返回 -1）。</summary>
    public int GetMtu()
    {
        try
        {
            var psi = new ProcessStartInfo("netsh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in new[] { "interface", "ipv4", "show", "subinterface", Name })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return -1;
            string outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            foreach (var raw in outp.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || !line.EndsWith(Name, StringComparison.OrdinalIgnoreCase)) continue;
                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 1 && int.TryParse(parts[0], out int v)) return v;
            }
        }
        catch { }
        return -1;
    }

    public void StartSession()
    {
        _session = WintunStartSession(_adapter, RingCapacity);
        if (_session == IntPtr.Zero)
            throw new InvalidOperationException("启动 Wintun 会话失败，Win32 错误码 " + Marshal.GetLastPInvokeError());
        _readEvent = WintunGetReadWaitEvent(_session);
    }

    /// <summary>等待一个可读事件，返回 false 表示超时。</summary>
    public bool WaitReadable(int milliseconds) => WaitForSingleObject(_readEvent, (uint)milliseconds) == 0;

    /// <summary>取一个报文；没有报文时返回 null。</summary>
    public byte[]? Receive()
    {
        IntPtr p = WintunReceivePacket(_session, out uint size);
        if (p == IntPtr.Zero) return null;
        var packet = new byte[size];
        Marshal.Copy(p, packet, 0, (int)size);
        WintunReleaseReceivePacket(_session, p);
        return packet;
    }

    /// <summary>写入一个报文；失败返回 false。</summary>
    public bool Send(ReadOnlySpan<byte> packet)
    {
        IntPtr p = WintunAllocateSendPacket(_session, (uint)packet.Length);
        if (p == IntPtr.Zero) return false;
        var buf = packet.ToArray();
        Marshal.Copy(buf, 0, p, buf.Length);
        WintunSendPacket(_session, p);
        return true;
    }

    private static void Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            p?.WaitForExit(15000);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_session != IntPtr.Zero) { try { WintunEndSession(_session); } catch { } _session = IntPtr.Zero; }
        if (_adapter != IntPtr.Zero) { try { WintunCloseAdapter(_adapter); } catch { } _adapter = IntPtr.Zero; }
    }
}

/// <summary>为每个访问者源 IP 添加 /32 路由，让其回程包走隧道。</summary>
internal sealed class RouteManager : IDisposable
{
    private readonly string _ifName;
    private readonly string _gatewayIp;
    private const int MaxRoutes = 1024;
    private readonly Dictionary<string, LinkedListNode<string>> _known = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private readonly object _lock = new();
    private bool _disposed;
    private bool _warned;

    public RouteManager(string ifName, string gatewayIp)
    {
        _ifName = ifName;
        _gatewayIp = gatewayIp;
    }

    public void Ensure(IPAddress address)
    {
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return;
        byte[] raw = address.GetAddressBytes();
        if (raw[0] == 0 || raw[0] >= 224) return; // 0.0.0.0 / 组播 / 保留地址不需要回程路由
        string ip = address.ToString();

        string? evict = null;
        lock (_lock)
        {
            if (_disposed) return;
            if (_known.TryGetValue(ip, out var node))
            {
                // LRU：活跃访问者保持在队尾，避免长连接被扫描流量挤出路由表
                if (node != _order.Last)
                {
                    _order.Remove(node);
                    _order.AddLast(node);
                }
                return;
            }
            if (_known.Count >= MaxRoutes && _order.First != null)
            {
                evict = _order.First.Value;
                _order.RemoveFirst();
                _known.Remove(evict);
            }
        }

        if (evict != null) Delete(evict);

        Add(ip);
        lock (_lock)
        {
            if (_disposed) return;
            if (!_known.ContainsKey(ip)) _known[ip] = _order.AddLast(ip);
        }
    }

    /// <summary>添加一条 /32 回程路由；失败只提示一次，且仍记入集合避免每包重试。</summary>
    private bool Add(string ip)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // 用命名参数，避免不同 Windows 版本对位置参数解释不一致
            foreach (var a in new[] { "interface", "ipv4", "add", "route",
                                      "prefix=" + ip + "/32", "interface=" + _ifName,
                                      "nexthop=" + _gatewayIp, "store=active" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            p?.WaitForExit(10000);
            if (p != null && p.ExitCode == 0) return true;
            if (!_warned)
            {
                _warned = true;
                string err = p == null ? "" : p.StandardError.ReadToEnd().Trim();
                Console.WriteLine("[警告] 添加回程路由失败 " + ip + "/32 -> " + _gatewayIp + "：" + err + "（该访问者的回包可能不走隧道）");
            }
        }
        catch { }
        return false;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _known.Clear();
            _order.Clear();
        }
    }

    private void Delete(string ip)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in new[] { "interface", "ipv4", "delete", "route", ip + "/32", _ifName, _gatewayIp, "store=active" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _known.Clear();
            _order.Clear();
        }
        // 回程路由都是 store=active 且绑定在 Wintun 网卡上，网卡关闭时由系统一并清除。
        // 上千条逐个 netsh 删除会让退出卡住几十秒，因此这里不再逐条删。
    }
}
