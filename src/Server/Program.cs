using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Ip.Tunnel;

namespace Ip.Tunnel.Server;

internal static class Program
{
    private sealed class TunnelConn : IDisposable
    {
        public TcpClient Client = null!;
        public NetworkStream Stream = null!;
        public SessionKeys Keys = null!;
        public byte[] Sid = Array.Empty<byte>();
        public ulong SendSeq;
        public ulong RecvNext;
        public readonly object WriteLock = new();
        public string Peer = "";

        public void Dispose()
        {
            try { Client.Dispose(); } catch { }
        }
    }

    private sealed class UdpFlow
    {
        public required TunnelConn T;
        public required IPEndPoint Client;
        public long LastTicks;
    }

    private static ServerConfig _cfg = null!;
    private static byte[] _psk = Array.Empty<byte>();
    private static readonly ConcurrentQueue<TunnelConn> _idle = new();
    private static readonly SemaphoreSlim _idleSignal = new(0);
    private static readonly List<TcpListener> _listeners = new();
    private static readonly List<UdpClient> _udpSockets = new();
    private static readonly ConcurrentDictionary<string, UdpFlow> _flows = new();
    private static volatile bool _stop;
    private static readonly object _logLock = new();
    private static long _sessions, _active, _bytesIn, _bytesOut;
    private static TunDevice? _tun;
    private static TunnelConn? _l3Peer;
    private static readonly object _l3Lock = new();

    private static int Main(string[] args)
    {
        try
        {
            _cfg = ServerConfig.Load(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("配置错误: " + ex.Message);
            return 2;
        }

        if (_cfg.ShowHelp) { PrintHelp(); return 0; }

        if (_cfg.Diag) { RunDiag(); return 0; }

        if (!File.Exists(_cfg.ConfigFile))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cfg.ConfigFile) ?? ServerConfig.Dir);
                File.WriteAllText(_cfg.ConfigFile, _cfg.BuildConfigFile());
                Console.WriteLine("已生成配置文件 " + _cfg.ConfigFile);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("写入配置文件失败: " + ex.Message);
            }
        }

        _psk = LoadPsk(_cfg);
        if (_psk.Length != 32)
        {
            Console.Error.WriteLine("PSK 无效：需要 64 位十六进制（32 字节）");
            return 2;
        }

        if (_cfg.ClientConfig)
        {
            Console.WriteLine(_cfg.BuildClientIni(Convert.ToHexString(_psk).ToLowerInvariant()));
            return 0;
        }

        Console.WriteLine("PSK 来源: " + _cfg.PskFile + "  前 8 位: " +
                          Convert.ToHexString(_psk).AsSpan(0, 4).ToString().ToLowerInvariant());

        if (_cfg.SetupOnly)
        {
            if (!EnvSetup.IsRoot)
            {
                Console.Error.WriteLine("--setup-only 需要 root 权限");
                return 3;
            }
            bool ok = EnvSetup.Apply(_cfg);
            Console.WriteLine(ok ? "环境配置完成" : "环境配置存在失败项，请查看上方输出");
            return ok ? 0 : 4;
        }

        if (OperatingSystem.IsLinux() && _cfg.AutoSetup && EnvSetup.IsRoot)
            EnvSetup.Apply(_cfg);

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; _stop = true; };

        if (_cfg.L3)
        {
            if (!OperatingSystem.IsLinux() || !EnvSetup.IsRoot)
            {
                Console.Error.WriteLine("L3 模式需要 Linux + root（TUN 设备）");
                return 3;
            }
            try
            {
                _tun = TunDevice.Open(_cfg.TunDev);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("打开 TUN 失败: " + ex.Message);
                return 6;
            }
            var tunThread = new Thread(TunLoop) { IsBackground = true, Name = "tun-read" };
            tunThread.Start();
        }

        try
        {
            StartTunnelListener();
            if (!_cfg.L3)
            {
                StartForwardListeners();
                StartUdpListeners();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("启动失败: " + ex.Message);
            return 5;
        }

        if (_cfg.L3)
            Log($"已启动  L3 透明模式  隧道 {_cfg.Bind}:{_cfg.Port}  TUN {_cfg.TunDev} {_cfg.TunIp}/24 MTU {_cfg.TunMtu}  " +
                $"入站 -> DNAT {_cfg.ClientIp}");
        else
            Log($"已启动  隧道端口 {_cfg.Bind}:{_cfg.Port}  转发 {( _cfg.AllMode ? "全部 TCP 端口" : _cfg.Ports)}" +
                (string.IsNullOrWhiteSpace(_cfg.UdpPorts) ? "" : "  UDP " + _cfg.UdpPorts));

        while (!_stop) Thread.Sleep(500);
        return 0;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
iptunnel-server —— 反向上网中继服务端

用法:
  iptunnel-server [选项]

选项:
  --mode <l4|l3>      l4=反向 TCP 中继（默认）；l3=透明隧道（真实来源 IP，需 TUN/root）
  --port <n>          TCP 隧道端口（默认 7000）
  --tun-name <名称>   l3 的 TUN 网卡名（默认 iptun0）
  --tun-ip <地址>     l3 服务端隧道地址（默认 10.10.0.1）
  --client-ip <地址>  l3 客户端隧道地址（默认 10.10.0.2）
  --ports <all|列表>   转发端口，all 表示全部 TCP 端口（默认 all）
  --udp-ports <列表>  额外转发的 UDP 端口，例如 53,3478
  --keep-ports <列表> 服务器自身保留端口（默认 22，SSH 必须在内）
  --proxy-ports <列表> 发送 PROXY 协议头的 TCP 端口（真实来源 IP）
  --psk <hex>         预共享密钥（64 位十六进制）
  --psk-file <路径>   密钥文件（默认 /etc/iptunnel/psk）
  --wan <网卡>        外网网卡，留空自动探测
  --client-config     输出 Windows 客户端 ini（含当前 PSK）
  --setup-only        只下发环境配置后退出
  --diag              打印配置 / iptables / TUN 状态后退出（排查用）
  --no-auto-setup     启动时不自动改 iptables
  -v, --verbose       详细日志
""");
    }

    // ---------------- 启动 ----------------

    private static void StartTunnelListener()
    {
        var listener = new TcpListener(IPAddress.Parse(_cfg.Bind), _cfg.Port);
        listener.Start(512);
        lock (_listeners) _listeners.Add(listener);

        var th = new Thread(() =>
        {
            while (!_stop)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch (SocketException) { if (_stop) return; Thread.Sleep(200); continue; }
                catch (ObjectDisposedException) { return; }

                ThreadPool.QueueUserWorkItem(_ => SetupTunnel(c));
            }
        })
        { IsBackground = true, Name = "tunnel-accept" };
        th.Start();
    }

    private static void SetupTunnel(TcpClient c)
    {
        try
        {
            c.NoDelay = true;
            Tune(c.Client);
            c.ReceiveTimeout = 10000;

            var s = c.GetStream();
            if (!Relay.ServerHandshake(s, _psk, out var keys, out var sid))
            {
                Log("握手失败 " + c.Client.RemoteEndPoint + "：对端密钥与本机不一致（本机 psk 前 8 位 " +
                    Convert.ToHexString(_psk).AsSpan(0, 4).ToString().ToLowerInvariant() + "）");
                c.Dispose();
                return;
            }

            var t = new TunnelConn
            {
                Client = c,
                Stream = s,
                Keys = keys,
                Sid = sid,
                Peer = c.Client.RemoteEndPoint?.ToString() ?? "?",
            };

            // 握手后第一条记录声明模式（L4 连接池 / L3 透明隧道）
            c.ReceiveTimeout = 4000;
            bool hasMode = Relay.ReadRecord(s, keys.RecvKey, sid, ref t.RecvNext, out var mtype, out var mpl);
            c.ReceiveTimeout = 0;

            byte mode = hasMode && mtype == RelayType.Mode && mpl.Length >= 1 ? mpl[0] : (byte)0;
            if (mode == Relay.ModeL3)
            {
                if (!_cfg.L3)
                {
                    Trace("客户端要求 L3，但服务端 MODE=" + _cfg.Mode + "，拒绝 " + t.Peer);
                    CloseWith(t, "服务端未启用 L3 模式");
                    return;
                }
                new Thread(() => AttachL3(t)) { IsBackground = true, Name = "l3-peer" }.Start();
                return;
            }

            if (_cfg.L3)
            {
                Trace("服务端为 L3 模式，拒绝 L4 客户端 " + t.Peer);
                CloseWith(t, "服务端为 L3 模式，请把客户端 mode 改为 l3");
                return;
            }

            if (mode == 0)
            {
                Trace("客户端未声明模式（版本过旧），拒绝 " + t.Peer);
                CloseWith(t, "客户端版本过旧");
                return;
            }

            _idle.Enqueue(t);
            _idleSignal.Release();
            Interlocked.Increment(ref _sessions);
            Trace("隧道连接 +1  " + t.Peer + "  空闲=" + _idle.Count);
        }
        catch
        {
            try { c.Dispose(); } catch { }
        }
    }

    private static void CloseWith(TunnelConn t, string reason)
    {
        try
        {
            lock (t.WriteLock)
                Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                  RelayType.Reject, System.Text.Encoding.UTF8.GetBytes(reason));
        }
        catch { }
        t.Dispose();
    }

    // ---------------- L3 透明隧道 ----------------

    private static void AttachL3(TunnelConn t)
    {
        TunnelConn? old;
        lock (_l3Lock) { old = _l3Peer; _l3Peer = t; }
        if (old != null) { Log("L3 通道被新连接替换  " + old.Peer); old.Dispose(); }

        Log("L3 通道已连接  " + t.Peer);
        int badWrites = 0;
        try
        {
            while (!_stop)
            {
                if (!Relay.ReadRecord(t.Stream, t.Keys.RecvKey, t.Sid, ref t.RecvNext,
                                      out var type, out var pl))
                    break;

                if (type == RelayType.Ip && pl.Length >= 20 && _tun != null)
                {
                    if ((pl[0] >> 4) != 4) continue;   // 隧道只承载 IPv4
                    try
                    {
                        _tun.Write(pl);
                        Interlocked.Add(ref _bytesIn, pl.Length);
                        badWrites = 0;
                    }
                    catch (Exception ex)
                    {
                        // 单个坏包不应打断整条通道；连续失败才认为设备不可用
                        if (++badWrites >= 20)
                        {
                            if (!_stop) Log("写入 TUN 连续失败: " + ex.Message);
                            break;
                        }
                        if (!_stop) Trace("丢弃无法写入 TUN 的报文（" + pl.Length + " 字节）: " + ex.Message);
                    }
                }
                else if (type == RelayType.Ping)
                {
                    lock (t.WriteLock)
                        Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                          RelayType.Pong, ReadOnlySpan<byte>.Empty);
                }
                else if (type == RelayType.Close)
                {
                    break;
                }
            }
        }
        catch { }

        lock (_l3Lock) { if (ReferenceEquals(_l3Peer, t)) _l3Peer = null; }
        t.Dispose();
        Log("L3 通道断开  " + t.Peer);
    }

    private static void TunLoop()
    {
        var buf = new byte[65536];
        while (!_stop)
        {
            int n;
            try { n = _tun!.Read(buf); }
            catch (Exception ex)
            {
                if (!_stop) Log("TUN 读取失败: " + ex.Message);
                break;
            }

            if (n <= 0)
            {
                if (_stop) break;
                Thread.Sleep(50);
                continue;
            }
            if (n < 20 || (buf[0] >> 4) != 4) continue;   // 只转发 IPv4

            var peer = Volatile.Read(ref _l3Peer);
            if (peer == null) continue;

            bool ok;
            lock (peer.WriteLock)
                ok = Relay.WriteRecord(peer.Stream, peer.Keys.SendKey, peer.Sid, ref peer.SendSeq,
                                       RelayType.Ip, buf.AsSpan(0, n));
            if (!ok) { peer.Dispose(); continue; }

            Interlocked.Add(ref _bytesOut, n);
        }
    }

    private static void StartForwardListeners()
    {
        if (_cfg.AllMode)
        {
            StartForwardListener(_cfg.AllPort, useOriginalDst: true);
            return;
        }

        foreach (int p in _cfg.ExplicitPorts())
            StartForwardListener(p, useOriginalDst: false);
    }

    private static void StartForwardListener(int port, bool useOriginalDst)
    {
        var listener = new TcpListener(IPAddress.Parse(_cfg.Bind), port);
        listener.Start(128);
        lock (_listeners) _listeners.Add(listener);

        var th = new Thread(() =>
        {
            while (!_stop)
            {
                TcpClient pub;
                try { pub = listener.AcceptTcpClient(); }
                catch (SocketException) { if (_stop) return; Thread.Sleep(100); continue; }
                catch (ObjectDisposedException) { return; }

                int target = port;
                if (useOriginalDst)
                {
                    target = GetOriginalDstPort(pub.Client);
                    if (target <= 0) { SafeClose(pub); continue; }
                }
                int dst = target;
                ThreadPool.QueueUserWorkItem(_ => Forward(pub, dst, 1));
            }
        })
        { IsBackground = true, Name = "forward-" + port };
        th.Start();
    }

    private static void StartUdpListeners()
    {
        foreach (var part in _cfg.UdpPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out int port) || port <= 0 || port > 65535) continue;
            StartUdpListener(port);
        }
    }

    private static void StartUdpListener(int port)
    {
        var u = new UdpClient(new IPEndPoint(IPAddress.Parse(_cfg.Bind), port));
        u.Client.ReceiveTimeout = 1000;
        lock (_udpSockets) _udpSockets.Add(u);

        var th = new Thread(() =>
        {
            while (!_stop)
            {
                IPEndPoint src = new(IPAddress.Any, 0);
                byte[] data;
                try { data = u.Receive(ref src); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { return; }

                var key = src + "|" + port;
                if (!_flows.TryGetValue(key, out var flow))
                {
                    flow = CreateUdpFlow(port, src, key);
                    if (flow == null) continue;
                    _flows[key] = flow;
                }

                flow.LastTicks = Environment.TickCount64;
                lock (flow.T.WriteLock)
                    Relay.WriteRecord(flow.T.Stream, flow.T.Keys.SendKey, flow.T.Sid,
                                      ref flow.T.SendSeq, RelayType.Udp, data);
            }
        })
        { IsBackground = true, Name = "udp-" + port };
        th.Start();
    }

    private static UdpFlow? CreateUdpFlow(int port, IPEndPoint src, string key)
    {
        var t = TakeTunnel(2000);
        if (t == null) { Trace("UDP 无空闲隧道 " + src); return null; }

        if (!SendAssign(t, port, 2)) { t.Dispose(); return null; }
        t.Client.ReceiveTimeout = 5000;
        bool ok = Relay.ReadRecord(t.Stream, t.Keys.RecvKey, t.Sid, ref t.RecvNext, out var type, out _)
                  && type == RelayType.Ready;
        t.Client.ReceiveTimeout = 0;
        if (!ok) { t.Dispose(); return null; }

        var flow = new UdpFlow { T = t, Client = src, LastTicks = Environment.TickCount64 };

        var reader = new Thread(() =>
        {
            var target = FindUdpSocket(port);
            while (!_stop)
            {
                if (!Relay.ReadRecord(t.Stream, t.Keys.RecvKey, t.Sid, ref t.RecvNext, out var rt, out var pl))
                    break;

                if (rt == RelayType.Udp && target != null)
                {
                    try { target.Send(pl, pl.Length, src); } catch { }
                }
                else if (rt == RelayType.Close) break;
            }

            _flows.TryRemove(key, out _);
            t.Dispose();
            Trace("UDP 会话结束 " + src);
        })
        { IsBackground = true };
        reader.Start();

        Trace("UDP 会话 " + src + " -> :" + port);
        return flow;
    }

    private static UdpClient? FindUdpSocket(int port)
    {
        lock (_udpSockets)
        {
            foreach (var u in _udpSockets)
            {
                if (((IPEndPoint)u.Client.LocalEndPoint!).Port == port) return u;
            }
        }
        return null;
    }

    // ---------------- 转发 ----------------

    private static void Forward(TcpClient pub, int port, byte proto)
    {
        TunnelConn? t = null;
        for (int attempt = 0; attempt < 3 && t == null; attempt++)
        {
            var cand = TakeTunnel(_cfg.QueueTimeout * 1000);
            if (cand == null) break;

            if (!SendAssign(cand, port, proto)) { cand.Dispose(); continue; }

            cand.Client.ReceiveTimeout = 6000;
            bool ok = Relay.ReadRecord(cand.Stream, cand.Keys.RecvKey, cand.Sid,
                                       ref cand.RecvNext, out var type, out _);
            cand.Client.ReceiveTimeout = 0;

            if (!ok || type != RelayType.Ready)
            {
                Trace("隧道分配失败(端口 " + port + ") " + type);
                cand.Dispose();
                continue;
            }
            t = cand;
        }

        if (t == null)
        {
            Log("没有可用隧道连接，拒绝 :" + port);
            SafeClose(pub);
            return;
        }

        if (_cfg.IsProxyPort(port))
        {
            var src = pub.Client.RemoteEndPoint as IPEndPoint;
            var dst = _cfg.AllMode ? GetOriginalDst(pub.Client) : pub.Client.LocalEndPoint as IPEndPoint;
            if (src == null || dst == null || !SendProxyLine(t, src, dst))
            {
                Log("PROXY 头发送失败 :" + port);
                SafeClose(pub);
                t.Dispose();
                return;
            }
            Trace("PROXY " + src + " 端口 " + port);
        }

        Interlocked.Increment(ref _active);
        try { Splice(pub, t, port); }
        finally { Interlocked.Decrement(ref _active); }
    }

    private static void Splice(TcpClient pub, TunnelConn t, int port)
    {
        var ps = pub.GetStream();
        var up = Task.Run(() => PumpPubToTunnel(ps, t));
        var down = Task.Run(() => PumpTunnelToPub(t, ps, pub));

        Task.WaitAny(up, down);

        try { pub.Client.Shutdown(SocketShutdown.Both); } catch { }
        SafeClose(pub);
        t.Dispose();
        try { up.Wait(2000); down.Wait(2000); } catch { }
        Trace("连接结束 :" + port + "  " + t.Peer);
    }

    private static void PumpPubToTunnel(Stream ps, TunnelConn t)
    {
        var buf = new byte[16384];
        try
        {
            while (true)
            {
                int n = ps.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                Interlocked.Add(ref _bytesIn, n);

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

    private static void PumpTunnelToPub(TunnelConn t, Stream ps, TcpClient pub)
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
                    ps.Write(pl);
                    Interlocked.Add(ref _bytesOut, pl.Length);
                }
                else if (type == RelayType.Close)
                {
                    try { pub.Client.Shutdown(SocketShutdown.Send); } catch { }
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

    /// <summary>发送 PROXY 协议 v1 头，让目标程序拿到真实访问者 IP。</summary>
    private static bool SendProxyLine(TunnelConn t, IPEndPoint src, IPEndPoint dst)
    {
        bool v6 = src.AddressFamily == AddressFamily.InterNetworkV6
                  || dst.AddressFamily == AddressFamily.InterNetworkV6;
        string line = "PROXY " + (v6 ? "TCP6 " : "TCP4 ")
                    + src.Address + " " + dst.Address + " " + src.Port + " " + dst.Port + "\r\n";
        var bytes = Encoding.ASCII.GetBytes(line);
        lock (t.WriteLock)
            return Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                     RelayType.Data, bytes);
    }

    private static bool SendAssign(TunnelConn t, int port, byte proto)
    {
        var payload = Relay.Packet(RelayType.Assign, port, proto);
        lock (t.WriteLock)
            return Relay.WriteRecord(t.Stream, t.Keys.SendKey, t.Sid, ref t.SendSeq,
                                     RelayType.Assign, payload);
    }

    private static TunnelConn? TakeTunnel(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            int remain = (int)(deadline - Environment.TickCount64);
            if (remain <= 0) return null;
            if (!_idleSignal.Wait(remain)) return null;
            if (!_idle.TryDequeue(out var t)) continue;

            try
            {
                if (t.Client.Client.Poll(0, SelectMode.SelectRead) && t.Client.Client.Available == 0)
                {
                    t.Dispose();
                    continue;
                }
            }
            catch { t.Dispose(); continue; }

            return t;
        }
    }

    // ---------------- 工具 ----------------

    private static void RunDiag()
    {
        Console.WriteLine("== iptunnel 诊断 ==");
        Console.WriteLine("root       : " + EnvSetup.IsRoot);
        Console.WriteLine("MODE       : " + _cfg.Mode);
        Console.WriteLine("PORT       : " + _cfg.Port);
        Console.WriteLine("PORTS      : " + _cfg.Ports + "    UDP: " + (_cfg.UdpPorts.Length > 0 ? _cfg.UdpPorts : "(无)"));
        Console.WriteLine("KEEP_PORTS : " + _cfg.KeepPorts);
        Console.WriteLine("AUTO_SETUP : " + _cfg.AutoSetup);
        if (_cfg.L3)
        {
            Console.WriteLine("TUN        : " + _cfg.TunDev + "  " + _cfg.TunIp + "/24 -> " + _cfg.ClientIp + "  MTU " + _cfg.TunMtu);
            string wan = _cfg.Wan.Length > 0 ? _cfg.Wan : EnvSetup.DetectWan();
            Console.WriteLine("WAN        : " + (wan.Length > 0 ? wan : "(未检测到！)"));
        }
        Console.WriteLine("PSK_FILE   : " + _cfg.PskFile + "   存在=" + File.Exists(_cfg.PskFile));

        Sh("iptables", "-t", "nat", "-S", "PREROUTING");
        Sh("iptables", "-t", "nat", "-L", "IPTUNNEL_L3", "-n", "-v");
        Sh("iptables", "-S", "FORWARD");
        Sh("iptables", "-t", "mangle", "-S", "FORWARD");
        if (_cfg.L3) Sh("ip", "-s", "link", "show", _cfg.TunDev);
        Sh("sysctl", "-n", "net.ipv4.ip_forward", "net.ipv4.conf.all.rp_filter");
        Sh("ss", "-lntp");

        Console.WriteLine();
        Console.WriteLine("提示: 访问时 IPTUNNEL_L3 计数不变 => 报文没匹配 DNAT（查 WAN/PORTS/安全组）；");
        Console.WriteLine("      计数增长但客户端没有下行 => 查 TUN 写入与隧道连接状态。");
    }

    private static void Sh(params string[] a)
    {
        Console.WriteLine();
        Console.WriteLine("$ " + string.Join(' ', a));
        try
        {
            var psi = new ProcessStartInfo(a[0])
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            for (int i = 1; i < a.Length; i++) psi.ArgumentList.Add(a[i]);
            using var p = Process.Start(psi);
            if (p == null) { Console.WriteLine("(无法执行)"); return; }
            string o = p.StandardOutput.ReadToEnd();
            string e = p.StandardError.ReadToEnd();
            p.WaitForExit(8000);
            Console.Write(o);
            if (e.Trim().Length > 0) Console.Write("[stderr] " + e.Trim() + "\n");
        }
        catch (Exception ex) { Console.WriteLine("(执行失败: " + ex.Message + ")"); }
    }

    private static byte[] LoadPsk(ServerConfig cfg)
    {
        string? hex = cfg.PskHex;
        if (string.IsNullOrWhiteSpace(hex) && File.Exists(cfg.PskFile))
            hex = File.ReadAllText(cfg.PskFile).Trim();

        if (string.IsNullOrWhiteSpace(hex))
        {
            hex = Convert.ToHexString(Crypto.Random(32));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cfg.PskFile) ?? ServerConfig.Dir);
                File.WriteAllText(cfg.PskFile, hex + "\n");
                Console.WriteLine("已生成 PSK 并写入 " + cfg.PskFile);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("无法写入 PSK 文件: " + ex.Message);
            }
        }

        hex = hex.Trim().Replace(" ", "").Replace("-", "");
        try { return Convert.FromHexString(hex); }
        catch { return Array.Empty<byte>(); }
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

    private static void SafeClose(TcpClient c)
    {
        try { c.Close(); } catch { }
    }

    private static void Log(string msg)
    {
        lock (_logLock) Console.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg);
    }

    private static void Trace(string msg)
    {
        if (_cfg.Verbose) Log(msg);
    }

    // ---------------- SO_ORIGINAL_DST ----------------

    [DllImport("libc", SetLastError = true)]
    private static extern int getsockopt(int sockfd, int level, int optname, byte[] optval, ref int optlen);

    private static int GetOriginalDstPort(Socket s) => GetOriginalDst(s)?.Port ?? 0;

    private static IPEndPoint? GetOriginalDst(Socket s)
    {
        if (!OperatingSystem.IsLinux()) return null;

        try
        {
            var buf = new byte[16];
            int len = buf.Length;
            if (getsockopt((int)s.Handle, 0 /*SOL_IP*/, 80 /*SO_ORIGINAL_DST*/, buf, ref len) != 0)
                return null;
            if (len < 8) return null;

            int port = (buf[2] << 8) | buf[3];
            var ip = new IPAddress(buf.AsSpan(4, 4));
            return new IPEndPoint(ip, port);
        }
        catch { return null; }
    }
}