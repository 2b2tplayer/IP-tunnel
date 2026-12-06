using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Ip.Tunnel;

namespace Ip.Tunnel.Client;

internal static class Program
{
    private sealed class Tunnel : IDisposable
    {
        public TcpClient Tcp = null!;
        public NetworkStream Stream = null!;
        public SessionKeys Keys = null!;
        public byte[] Sid = Array.Empty<byte>();
        public ulong SendSeq;
        public ulong RecvNext;
        public long LastRecv = Environment.TickCount64;
        public readonly object WriteLock = new();

        public void Dispose()
        {
            try { Tcp.Dispose(); } catch { }
        }
    }

    private static ClientConfig _cfg = null!;
    private static volatile bool _stop;
    private static string _lastReject = "";
    private static int _busy;
    private static int _announced;
    private static int _hsWarned;
    private static long _l3UpPkts, _l3DownPkts, _l3UpBytes, _l3DownBytes;
    private static int _l3FirstDown;

    private static int Main(string[] args)
    {
        // GUI 子系统：默认不创建控制台窗口（任务栏无条目）。加 --console 才附加/新建控制台看实时日志。
        ConsoleHost.Init(args);

        if (args.Any(a => a.Equals("--stop", StringComparison.OrdinalIgnoreCase)))
        {
            StopRunning();
            return 0;
        }

        _cfg = ClientConfig.Load(args);
        if (_cfg.ShowHelp) { Help(); return 0; }

        if (_cfg.GenOnly || !File.Exists(_cfg.Path))
        {
            WriteTemplate(_cfg.Path);
            return 0;
        }

        _cfg.ReadFile();
        if (!_cfg.Valid(out string err))
        {
            Console.Error.WriteLine("配置错误: " + err);
            Console.Error.WriteLine("配置文件: " + _cfg.Path);
            Pause();
            return 2;
        }

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; _stop = true; };

        Console.WriteLine("iptunnel 客户端");
        Console.WriteLine("  服务端    " + _cfg.Server + ":" + _cfg.Port);
        if (_cfg.IsL3)
            Console.WriteLine("  模式      L3 透明隧道（真实来源 IP）");
        else
        {
            Console.WriteLine("  模式      L4 反向中继（应用看到 127.0.0.1）");
            Console.WriteLine("  转发目标  " + _cfg.Target + ":<原端口>");
            Console.WriteLine("  连接池    " + _cfg.Pool);
            Console.WriteLine("  提示      需要真实来源 IP，请把配置文件改为 mode=l3");
        }
        Console.WriteLine("  配置文件  " + _cfg.Path);
        Console.WriteLine();

        if (_cfg.IsL3)
        {
            if (!IsAdmin())
            {
                RelaunchElevated(args);
                return 0;
            }
            return RunL3();
        }

        for (int i = 0; i < _cfg.Pool; i++)
        {
            var th = new Thread(Worker) { IsBackground = true, Name = "tunnel-" + i };
            th.Start();
            Thread.Sleep(40);
        }

        while (!_stop) Thread.Sleep(500);
        return 0;
    }

    private static void Worker()
    {
        while (!_stop)
        {
            Tunnel? t = null;
            try
            {
                var tcp = ConnectTarget(_cfg.Server, _cfg.Port, 8000)
                          ?? throw new IOException("连接服务端超时");
                tcp.NoDelay = true;
                Tune(tcp.Client);
                tcp.ReceiveTimeout = 10000;

                var s = tcp.GetStream();
                if (!Relay.ClientHandshake(s, _cfg.Psk, out var keys, out var sid))
                {
                    tcp.Dispose();
                    if (Interlocked.Exchange(ref _hsWarned, 1) == 0)
                        Console.Error.WriteLine("握手失败：服务端拒绝了本机密钥（本机 psk 前 8 位 " +
                            _cfg.PskHex.Substring(0, 8) + "）。请核对服务端 /etc/iptunnel/psk，或运行 iptunnel-server --client-config 重新获取客户端配置");
                    throw new IOException("握手失败");
                }

                tcp.ReceiveTimeout = 0;
                t = new Tunnel { Tcp = tcp, Stream = s, Keys = keys, Sid = sid };

                if (!Send(t, RelayType.Mode, new[] { Relay.ModeL4 }))
                {
                    Trace("声明模式失败");
                    t.Dispose();
                    continue;
                }

                if (Interlocked.Exchange(ref _announced, 1) == 0)
                    Console.WriteLine("已连接  隧道就绪，等待转发请求");

                if (!WaitAssign(t, out byte proto, out int port))
                {
                    t.Dispose();
                    Thread.Sleep(500);
                    continue;
                }

                Trace("分配 " + (proto == 2 ? "udp" : "tcp") + ":" + port);
                if (proto == 2) ServeUdp(t, port);
                else ServeTcp(t, port);
            }
            catch (Exception ex)
            {
                Trace("隧道异常: " + ex.Message);
                t?.Dispose();
                Thread.Sleep(2000);
            }
        }
    }

    private static bool WaitAssign(Tunnel t, out byte proto, out int port)
    {
        proto = 0;
        port = 0;

        while (!_stop)
        {
            if (!Relay.ReadRecord(t.Stream, t.Keys.RecvKey, t.Sid, ref t.RecvNext,
                                  out var type, out var pl))
                return false;

            if (type == RelayType.Assign && pl.Length >= 3)
            {
                proto = pl[0];
                port = (pl[1] << 8) | pl[2];
                return true;
            }

            if (type == RelayType.Reject)
            {
                ReportReject(pl);
                return false;
            }

            if (type == RelayType.Ping)
                Send(t, RelayType.Pong, ReadOnlySpan<byte>.Empty);
        }
        return false;
    }

    private static void ReportReject(byte[] payload)
    {
        string msg = System.Text.Encoding.UTF8.GetString(payload);
        if (msg == _lastReject) return;
        _lastReject = msg;
        Console.Error.WriteLine("服务端拒绝: " + msg);
    }

    // ---------------- TCP ----------------

    private static void ServeTcp(Tunnel t, int port)
    {
        var target = ConnectTarget(_cfg.Target, port, 5000);
        if (target == null)
        {
            Console.Error.WriteLine("无法连接本机服务 " + _cfg.Target + ":" + port + "（服务未启动？）");
            Send(t, RelayType.Reject, ReadOnlySpan<byte>.Empty);
            t.Dispose();
            return;
        }

        target.NoDelay = true;
        Tune(target.Client);
        Send(t, RelayType.Ready, ReadOnlySpan<byte>.Empty);

        int n = Interlocked.Increment(ref _busy);
        if (_cfg.Verbose) Console.WriteLine($"[+] tcp:{port}  (并发 {n})");

        var ts = target.GetStream();
        var up = Task.Run(() => PumpTargetToTunnel(ts, t));
        var down = Task.Run(() => PumpTunnelToTarget(t, ts, target));

        Task.WaitAny(up, down);

        try { target.Client.Shutdown(SocketShutdown.Both); } catch { }
        try { target.Close(); } catch { }
        t.Dispose();
        try { up.Wait(2000); down.Wait(2000); } catch { }

        Interlocked.Decrement(ref _busy);
        if (_cfg.Verbose) Console.WriteLine($"[-] tcp:{port}  (并发 {_busy})");
    }

    private static void PumpTargetToTunnel(Stream ts, Tunnel t)
    {
        var buf = new byte[16384];
        try
        {
            while (true)
            {
                int n = ts.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                lock (t.WriteLock)
                {
                    if (!Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                           RelayType.Data, buf.AsSpan(0, n)))
                        return;
                }
            }

            lock (t.WriteLock)
                Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                  RelayType.Close, new byte[] { 1 });
        }
        catch { }
    }

    private static void PumpTunnelToTarget(Tunnel t, Stream ts, TcpClient target)
    {
        try
        {
            while (true)
            {
                if (!Relay.ReadRecord(t.Stream, t.Keys.RecvKey, t.Sid, ref t.RecvNext,
                                      out var type, out var pl))
                    return;

                if (type == RelayType.Data)
                {
                    ts.Write(pl);
                }
                else if (type == RelayType.Close)
                {
                    try { target.Client.Shutdown(SocketShutdown.Send); } catch { }
                    return;
                }
                else if (type == RelayType.Reject)
                {
                    ReportReject(pl);
                    return;
                }
                else if (type == RelayType.Ping)
                {
                    lock (t.WriteLock)
                        Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                          RelayType.Pong, ReadOnlySpan<byte>.Empty);
                }
            }
        }
        catch { }
    }

    // ---------------- UDP ----------------

    private static void ServeUdp(Tunnel t, int port)
    {
        var udp = new UdpClient();
        try { udp.Connect(_cfg.Target, port); }
        catch
        {
            Send(t, RelayType.Reject, ReadOnlySpan<byte>.Empty);
            t.Dispose();
            return;
        }

        Send(t, RelayType.Ready, ReadOnlySpan<byte>.Empty);

        bool stop = false;
        var reader = new Thread(() =>
        {
            while (!stop && !_stop)
            {
                if (!Relay.ReadRecord(t.Stream, t.Keys.RecvKey, t.Sid, ref t.RecvNext,
                                      out var type, out var pl))
                    break;

                if (type == RelayType.Udp)
                {
                    try { udp.Send(pl, pl.Length); } catch { }
                }
                else if (type == RelayType.Close) break;
            }

            stop = true;
            try { udp.Close(); } catch { }
            t.Dispose();
        })
        { IsBackground = true };
        reader.Start();

        try
        {
            udp.Client.ReceiveTimeout = 1000;
            var buf = new byte[65535];
            while (!stop && !_stop)
            {
                int n;
                try { n = udp.Client.Receive(buf); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                if (n <= 0) continue;

                lock (t.WriteLock)
                {
                    if (!Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                           RelayType.Udp, buf.AsSpan(0, n)))
                        break;
                }
            }
        }
        catch { }

        try { udp.Close(); } catch { }
        t.Dispose();
    }

    // ---------------- L3 透明隧道 ----------------

    private static bool IsAdmin()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static void RelaunchElevated(string[] args)
    {
        string? exe = Environment.ProcessPath;
        if (exe == null) { Console.Error.WriteLine("无法获取程序路径"); return; }

        Console.WriteLine("L3 模式需要管理员权限，正在请求提权...");
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("提权失败: " + ex.Message);
            Console.Error.WriteLine("请右键 iptunnel-client.exe -> 以管理员身份运行");
            Pause();
        }
    }

    private static int RunL3()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("L3 模式仅支持 Windows 客户端");
            return 2;
        }

        WintunAdapter adapter;
        try
        {
            adapter = WintunAdapter.OpenOrCreate("IP", "IP");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("初始化虚拟网卡失败: " + ex.Message);
            Console.Error.WriteLine("l3 模式需要：管理员权限 + wintun.dll");
            Pause();
            return 3;
        }

        RouteManager? routes = null;
        try
        {
            int mtu = adapter.Configure(_cfg.L3Ip, "255.255.255.0", _cfg.L3Mtu);
            adapter.StartSession();
            routes = new RouteManager("IP", _cfg.L3Gateway);

            Console.WriteLine("L3 网卡就绪: IP " + _cfg.L3Ip + "/24  MTU " + mtu + "  （任务管理器里显示为 IP）");
            if (mtu != _cfg.L3Mtu)
                Console.WriteLine("[警告] 网卡 MTU 设置失败：期望 " + _cfg.L3Mtu + "，实际 " + mtu + "，大报文可能被丢弃");
            Console.WriteLine("按 Ctrl+C 退出");
            Console.WriteLine();

            while (!_stop)
            {
                Tunnel? t = null;
                try
                {
                    var tcp = ConnectTarget(_cfg.Server, _cfg.Port, 8000)
                              ?? throw new IOException("连接服务端超时");
                    tcp.NoDelay = true;
                    Tune(tcp.Client);
                    tcp.ReceiveTimeout = 10000;

                    var s = tcp.GetStream();
                    if (!Relay.ClientHandshake(s, _cfg.Psk, out var keys, out var sid))
                    {
                        tcp.Dispose();
                        Console.WriteLine("握手失败：服务端拒绝了本机密钥（本机 psk 前 8 位 " +
                            _cfg.PskHex.Substring(0, 8) + "），通常是服务端 psk 与配置文件不一致");
                        throw new IOException("握手失败");
                    }

                    tcp.ReceiveTimeout = 0;
                    t = new Tunnel { Tcp = tcp, Stream = s, Keys = keys, Sid = sid };

                    if (!Send(t, RelayType.Mode, new[] { Relay.ModeL3 }))
                    {
                        t.Dispose();
                        t = null;
                        throw new IOException("声明 L3 模式失败");
                    }

                    Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] L3 通道已连接 " +
                                      _cfg.Server + ":" + _cfg.Port);

                    var conn = t!;
                    var up = new Thread(() => PumpWintunToTunnel(adapter, conn))
                        { IsBackground = true, Name = "l3-up" };
                    var down = new Thread(() => PumpTunnelToWintun(conn, adapter, routes))
                        { IsBackground = true, Name = "l3-down" };
                    var ka = new Thread(() => L3KeepAlive(conn))
                        { IsBackground = true, Name = "l3-ka" };
                    var mon = new Thread(() => L3Monitor(conn, down))
                        { IsBackground = true, Name = "l3-mon" };
                    up.Start();
                    down.Start();
                    ka.Start();
                    mon.Start();

                    while (!_stop && down.IsAlive)
                    {
                        Thread.Sleep(200);
                        if (Environment.TickCount64 - conn.LastRecv > 60000)
                        {
                            Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] L3 通道 60 秒无回应，重建");
                            conn.Dispose();
                            break;
                        }
                    }
                    conn.Dispose();
                    t = null;
                    Thread.Sleep(300);
                }
                catch (Exception ex)
                {
                    if (!_stop) Trace("L3 通道异常: " + ex.Message);
                }
                finally
                {
                    t?.Dispose();
                    // 隧道重连不清理路由：Wintun 网卡保持打开，访问者 /32 路由继续有效，
                    // 清理反而会在断线期间让回程包走物理网卡。
                }

                if (!_stop) Thread.Sleep(1000);
            }
        }
        finally
        {
            routes?.Dispose();
            adapter.Dispose();
        }

        return 0;
    }

    private static void PumpWintunToTunnel(WintunAdapter adapter, Tunnel t)
    {
        try
        {
            while (!_stop)
            {
                if (!adapter.WaitReadable(500)) continue;

                // 参考实现：一次事件把网卡里的报文全部抽干，逐包完整发出
                while (!_stop)
                {
                    var packet = adapter.Receive();
                    if (packet == null) break;
                    if (packet.Length < 20 || (packet[0] >> 4) != 4) continue; // 只转发 IPv4

                    bool ok;
                    lock (t.WriteLock)
                        ok = Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                               RelayType.Ip, packet);
                    if (ok)
                    {
                        Interlocked.Increment(ref _l3UpPkts);
                        Interlocked.Add(ref _l3UpBytes, packet.Length);
                    }
                    else
                    {
                        // 不能只退出一个泵，否则隧道会变成单向假死，必须整体重建
                        Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] L3 上行写入失败，重建通道");
                        t.Dispose();
                        return;
                    }
                }
            }
        }
        catch (Exception ex) { if (!_stop) Trace("L3 上行异常: " + ex.Message); }
        t.Dispose();
    }

    private static void PumpTunnelToWintun(Tunnel t, WintunAdapter adapter, RouteManager routes)
    {
        try
        {
            while (!_stop)
            {
                if (!Relay.ReadRecord(t.Stream, t.Keys.RecvKey, t.Sid, ref t.RecvNext,
                                      out var type, out var pl))
                    return;
                t.LastRecv = Environment.TickCount64;   // 心跳/超时基准

                if (type == RelayType.Ip && pl.Length >= 20 && (pl[0] >> 4) == 4)
                {
                    Interlocked.Increment(ref _l3DownPkts);
                    Interlocked.Add(ref _l3DownBytes, pl.Length);
                    if (Interlocked.Exchange(ref _l3FirstDown, 1) == 0)
                        Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] L3 首个下行报文: " + DescribeV4(pl));

                    // 先把回程 /32 路由准备好，再把报文交给 Windows
                    routes.Ensure(new IPAddress(pl.AsSpan(12, 4)));

                    for (int i = 0; i < 100; i++)
                    {
                        if (adapter.Send(pl)) break;
                        Thread.Sleep(1);
                    }
                }
                else if (type == RelayType.Reject)
                {
                    ReportReject(pl);
                    return;
                }
                else if (type == RelayType.Ping)
                {
                    lock (t.WriteLock)
                        Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                          RelayType.Pong, ReadOnlySpan<byte>.Empty);
                }
            }
        }
        catch (Exception ex) { if (!_stop) Trace("L3 下行异常: " + ex.Message); }
        try { t.Dispose(); } catch { }
    }

    /// <summary>把 IPv4 报文头翻译成可读的 5 元组，便于定位。</summary>
    private static string DescribeV4(byte[] p)
    {
        try
        {
            int ihl = (p[0] & 0x0f) * 4;
            byte proto = p[9];
            string name = proto == 6 ? "tcp" : proto == 17 ? "udp" : proto == 1 ? "icmp" : ("ip" + proto);
            int sp = 0, dp = 0;
            if ((proto == 6 || proto == 17) && p.Length >= ihl + 4)
            {
                sp = (p[ihl] << 8) | p[ihl + 1];
                dp = (p[ihl + 2] << 8) | p[ihl + 3];
            }
            return new IPAddress(p.AsSpan(12, 4)) + ":" + sp + " -> " +
                   new IPAddress(p.AsSpan(16, 4)) + ":" + dp + "  " + name;
        }
        catch { return p.Length + " 字节"; }
    }

    private static string FmtBytes(long b) =>
        b >= 1024 * 1024 ? (b / 1048576.0).ToString("0.0") + " MB"
        : b >= 1024 ? (b / 1024.0).ToString("0.0") + " KB"
        : b + " B";

    /// <summary>每 15 秒汇报一次 L3 流量；45 秒还收不到下行就给出排查提示。</summary>
    private static void L3Monitor(Tunnel t, Thread down)
    {
        long lastUp = 0, lastDown = 0;
        long start = Environment.TickCount64;
        bool hinted = false;

        while (!_stop && down.IsAlive)
        {
            Thread.Sleep(15000);
            if (_stop) break;

            long u = Interlocked.Read(ref _l3UpPkts);
            long d = Interlocked.Read(ref _l3DownPkts);

            if (u != lastUp || d != lastDown)
            {
                lastUp = u; lastDown = d;
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] L3 流量  上行 " +
                                  u + " 包/" + FmtBytes(Interlocked.Read(ref _l3UpBytes)) +
                                  "  下行 " + d + " 包/" + FmtBytes(Interlocked.Read(ref _l3DownBytes)));
            }
            else if (!hinted && d == 0 && Environment.TickCount64 - start > 45000)
            {
                hinted = true;
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] 已有 45 秒未收到任何下行报文：");
                Console.WriteLine("  说明访问请求没有从服务端到达本机。请检查：");
                Console.WriteLine("  1) 服务端 server.conf 的 PORTS=all（或包含目标端口），MODE=l3");
                Console.WriteLine("  2) 服务端 iptables -t nat -L IPTUNNEL_L3 -n -v 的计数是否增长");
                Console.WriteLine("  3) 阿里云安全组是否放行该端口");
                Console.WriteLine("  4) 服务端启动日志里 iptun0 是否创建成功、WAN 是否识别正确");
            }
        }
    }

    /// <summary>L3 心跳：每 15 秒一条 Ping，服务端回 Pong；写失败说明链路已断。</summary>
    private static void L3KeepAlive(Tunnel t)
    {
        while (!_stop)
        {
            Thread.Sleep(15000);
            if (_stop) break;
            bool ok;
            try
            {
                lock (t.WriteLock)
                    ok = Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                           RelayType.Ping, ReadOnlySpan<byte>.Empty);
            }
            catch { ok = false; }
            if (!ok) { t.Dispose(); return; }
        }
    }

    // ---------------- 工具 ----------------

    private static bool Send(Tunnel t, RelayType type, ReadOnlySpan<byte> payload)
    {
        lock (t.WriteLock)
            return Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq, type, payload);
    }

    private static TcpClient? ConnectTarget(string host, int port, int timeoutMs)
    {
        try
        {
            var c = new TcpClient();
            var ar = c.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
            {
                c.Dispose();
                return null;
            }
            c.EndConnect(ar);
            return c;
        }
        catch
        {
            return null;
        }
    }

    private static void Tune(Socket s)
    {
        try
        {
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch { }
    }

    private static void Trace(string msg)
    {
        if (_cfg.Verbose) Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  " + msg);
    }

    /// <summary>--stop：结束已在运行的客户端（隐藏模式下没有窗口可关，用这个或任务管理器）。</summary>
    private static void StopRunning()
    {
        int self = Environment.ProcessId;
        int n = 0;
        foreach (var proc in Process.GetProcessesByName("iptunnel-client"))
        {
            if (proc.Id == self) continue;
            try { proc.Kill(true); n++; } catch { }
            finally { proc.Dispose(); }
        }
        Console.WriteLine(n > 0 ? "已停止 " + n + " 个客户端进程" : "没有找到运行中的客户端");
    }

    private static void Pause()
    {
        try { Console.WriteLine("按回车退出..."); Console.ReadLine(); } catch { }
    }

    private static void Help()
    {
        Console.WriteLine("""
iptunnel-client —— 反向上网中继客户端

首次运行会在 exe 同目录生成 iptunnel-client.ini，填入服务端地址与 psk 后再次运行。

选项:
  --config <路径>   指定配置文件
  --server <地址>   覆盖服务端地址
  --port <端口>     覆盖隧道端口
  --psk <hex>       覆盖密钥
  --target <地址>   覆盖本机目标地址（默认 127.0.0.1）
  --pool <数量>     连接池大小（l4 模式，默认 16）
  --mode <l3|l4>    l3=透明隧道（真实 IP，管理员）；l4=反向中继（默认 l3）
  --gen             只生成配置模板
  -v, --verbose     详细日志
""");
    }

    private static void WriteTemplate(string path)
    {
        try
        {
            File.WriteAllText(path, ClientConfig.Template, new UTF8Encoding(false));
            Console.WriteLine("已生成配置模板: " + path);
            Console.WriteLine("请填写 server 与 psk（服务端安装结束时会打印完整内容），保存后重新运行本程序。");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("写入配置失败: " + ex.Message);
        }
        Pause();
    }
}

internal sealed class ClientConfig
{
    public string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "iptunnel-client.ini");
    public string Server = "";
    public int Port = Relay.DefaultPort;
    public string PskHex = "";
    public byte[] Psk = Array.Empty<byte>();
    public string Target = "127.0.0.1";
    public int Pool = 16;
    public string Mode = "l3";          // l3=透明隧道（真实 IP，需管理员）；l4=反向 TCP 中继
    public string L3Ip = "10.10.0.2";   // 客户端 Wintun 地址（需与服务端 CLIENT_IP 一致）
    public string L3Gateway = "10.10.0.1";
    public int L3Mtu = 1500;
    public bool IsL3 => Mode.Trim().Equals("l3", StringComparison.OrdinalIgnoreCase);
    public bool Verbose;
    public bool ShowHelp;
    public bool GenOnly;

    public static string Template => String.Join("\n", new[]
    {
        "# ===== iptunnel 客户端配置 =====",
        "# 服务端公网 IP 或域名",
        "server=",
        "# 隧道端口（与服务端 server.conf 的 PORT 相同）",
        "port=" + Relay.DefaultPort,
        "# 与服务端 /etc/iptunnel/psk 内容完全相同（64 位十六进制）",
        "psk=",
        "",
        "# 工作模式（必须与服务端一致）",
        "#   l3 = 透明隧道：所有程序看到真实来源 IP，需要管理员权限 + wintun.dll",
        "#   l4 = 反向 TCP 中继：免管理员，但应用看到 127.0.0.1",
        "mode=l3",
        "",
        "# 本机被访问的服务地址（l4 模式使用；l3 模式由系统路由决定，无需填写）",
        "target=127.0.0.1",
        "",
        "# l4 模式常驻空闲隧道数，等于最大并发连接数（l3 忽略）",
        "pool=16",
        "",
        "# 详细日志",
        "verbose=false",
        ""
    });

    public static ClientConfig Load(string[] args)
    {
        var c = new ClientConfig();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config": if (i + 1 < args.Length) c.Path = args[++i]; break;
                case "--server": if (i + 1 < args.Length) c.Server = args[++i]; break;
                case "--port": if (i + 1 < args.Length && int.TryParse(args[++i], out int p)) c.Port = p; break;
                case "--psk": if (i + 1 < args.Length) c.PskHex = args[++i]; break;
                case "--target": if (i + 1 < args.Length) c.Target = args[++i]; break;
                case "--mode": if (i + 1 < args.Length) c.Mode = args[++i]; break;
                case "--pool": if (i + 1 < args.Length && int.TryParse(args[++i], out int n)) c.Pool = n; break;
                case "--gen": c.GenOnly = true; break;
                case "-v": case "--verbose": c.Verbose = true; break;
                case "-h": case "--help": c.ShowHelp = true; break;
            }
        }

        if (!c.ShowHelp && File.Exists(c.Path)) c.ReadFile();
        return c;
    }

    public void ReadFile()
    {
        foreach (var raw in File.ReadAllLines(Path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;

            int eq = line.IndexOf('=');
            if (eq <= 0) continue;

            string key = line.Substring(0, eq).Trim().ToLowerInvariant();
            string val = line.Substring(eq + 1).Trim().Trim('"', '\'');

            switch (key)
            {
                case "server": case "host": Server = val; break;
                case "port": if (int.TryParse(val, out int p)) Port = p; break;
                case "psk": case "key": PskHex = val; break;
                case "target": case "address": Target = val; break;
                case "mode": Mode = val; break;
                case "l3_ip": case "tun_ip": L3Ip = val; break;
                case "l3_gateway": case "tun_gateway": L3Gateway = val; break;
                case "l3_mtu": case "tun_mtu": if (int.TryParse(val, out int m)) L3Mtu = m; break;
                case "pool": if (int.TryParse(val, out int n)) Pool = n; break;
                case "verbose": Verbose = val is "1" or "true" or "yes" or "on"; break;
            }
        }
    }

    public bool Valid(out string error)
    {
        if (string.IsNullOrWhiteSpace(Server)) { error = "server 不能为空"; return false; }
        if (Port <= 0 || Port > 65535) { error = "port 无效"; return false; }
        if (Pool < 1) Pool = 1;
        if (Pool > 128) Pool = 128;
        if (string.IsNullOrWhiteSpace(Target)) Target = "127.0.0.1";
        if (!Mode.Equals("l3", StringComparison.OrdinalIgnoreCase) && !Mode.Equals("l4", StringComparison.OrdinalIgnoreCase))
        { error = "mode 只能是 l3 或 l4"; return false; }
        if (L3Mtu < 576 || L3Mtu > 1500) L3Mtu = 1500;

        string hex = (PskHex ?? "").Replace(" ", "").Replace("-", "");
        try { Psk = Convert.FromHexString(hex); }
        catch { error = "psk 不是合法的十六进制"; return false; }
        if (Psk.Length != 32) { error = "psk 必须是 64 位十六进制"; return false; }

        error = "";
        return true;
    }
}

/// <summary>
/// 隐藏控制台：本程序是 GUI 子系统，启动时完全没有窗口、任务栏也不留条目。
/// 需要看实时日志时加 --console：优先附加到调用者的控制台，否则新建一个。
/// 标准输出同时写入 exe 同目录的 iptunnel-client.log（超过 5 MB 轮转一次）。
/// </summary>
internal static class ConsoleHost
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    private static readonly object Gate = new();
    private static StreamWriter? _log;
    private static TextWriter? _console;

    public static string LogPath { get; private set; } = "";

    public static void Init(string[] args)
    {
        if (args.Any(a => a.Equals("--console", StringComparison.OrdinalIgnoreCase)) && GetConsoleWindow() == IntPtr.Zero)
        {
            try { AttachConsole(0xFFFFFFFF); } catch { }
            if (GetConsoleWindow() == IntPtr.Zero)
            {
                try { AllocConsole(); } catch { }
            }
            if (GetConsoleWindow() != IntPtr.Zero)
            {
                try
                {
                    _console = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 4096) { AutoFlush = true };
                }
                catch { }
            }
        }

        OpenLog();
        Console.SetOut(new Tee());
        Console.SetError(new Tee());
        Console.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  iptunnel-client 启动  pid=" + Environment.ProcessId);
    }

    private static void OpenLog()
    {
        foreach (var dir in new[] { AppContext.BaseDirectory,
                                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "iptunnel") })
        {
            try
            {
                string path = Path.Combine(dir, "iptunnel-client.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 5 * 1024 * 1024)
                {
                    try { File.Move(path, path + ".1", true); } catch { }
                }
                var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _log = new StreamWriter(fs, new UTF8Encoding(true), 8192) { AutoFlush = true };
                LogPath = path;
                return;
            }
            catch { }
        }
    }

    private sealed class Tee : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        private static void Emit(Action<TextWriter> write)
        {
            lock (Gate)
            {
                if (_log != null) { try { write(_log); } catch { } }
                if (_console != null) { try { write(_console); } catch { } }
            }
        }

        public override void Write(char value) => Emit(w => w.Write(value));
        public override void Write(string? value) => Emit(w => w.Write(value));
        public override void WriteLine(string? value) => Emit(w => w.WriteLine(value));
        public override void WriteLine() => Emit(w => w.WriteLine());
        public override void Flush()
        {
            lock (Gate)
            {
                try { _log?.Flush(); } catch { }
                try { _console?.Flush(); } catch { }
            }
        }
    }
}

