namespace Ip.Tunnel.Server;

/// <summary>
/// 服务端配置：默认值 &lt; /etc/iptunnel/server.conf &lt; 命令行参数 &lt; 环境变量。
/// v2 模型：TCP 隧道端口 + 端口转发（不再需要 TAP / DNAT）。
/// </summary>
internal sealed class ServerConfig
{
    public const string Dir = "/etc/iptunnel";
    public const string DefaultConfigFile = "/etc/iptunnel/server.conf";

    public string Bind = "0.0.0.0";
    public string Mode = "l3";                // l3=透明隧道（真实来源 IP，默认）；l4=反向 TCP 中继
    public string TunDev = "iptun0";          // l3 模式的服务端 TUN 网卡名
    public string TunIp = "10.10.0.1";        // l3 模式服务端隧道地址（网关）
    public string ClientIp = "10.10.0.2";     // l3 模式客户端隧道地址（所有入站流量被 DNAT 到这里）
    public int TunMtu = 1500;                 // 隧道内层 MTU（TCP 承载，不消耗外层 MTU）
    public int Port = Relay.DefaultPort;      // TCP 隧道端口
    public string Ports = "all";              // all 或 3389,80,443
    public int AllPort = Relay.AllPort;       // all 模式下 REDIRECT 落地端口
    public string UdpPorts = "";              // 53,3478（UDP 需显式列出）
    public string KeepPorts = "22";           // 服务器自身保留端口
    public int QueueTimeout = 60;              // 无空闲隧道时排队等待秒数
    public string ProxyPorts = "";             // 这些 TCP 端口会先发送 PROXY 协议头（真实来源 IP）
    public string? PskHex;
    public string PskFile = "/etc/iptunnel/psk";
    public string Wan = "";
    public bool AutoSetup = true;
    public bool Verbose;
    public bool SetupOnly;
    public bool ClientConfig;
    public bool Diag;
    public bool ShowHelp;
    public string ConfigFile = DefaultConfigFile;

    public static ServerConfig Load(string[] args)
    {
        var c = new ServerConfig { ConfigFile = Environment.GetEnvironmentVariable("IPTUNNEL_CONFIG") ?? DefaultConfigFile };
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--config") c.ConfigFile = args[i + 1];

        c.LoadFile(c.ConfigFile);
        c.ApplyEnv();
        c.ApplyArgs(args);
        if (c.SetupOnly) c.AutoSetup = true;
        if (string.IsNullOrWhiteSpace(c.Ports)) c.Ports = "all";
        return c;
    }

    public bool AllMode => Ports.Trim().Equals("all", StringComparison.OrdinalIgnoreCase);

    public bool L3 => Mode.Trim().Equals("l3", StringComparison.OrdinalIgnoreCase);

    /// <summary>隧道网段（按 /24 计算，如 10.10.0.0/24）。</summary>
    public string TunSubnet
    {
        get
        {
            var b = System.Net.IPAddress.TryParse(TunIp, out var a) ? a.GetAddressBytes() : null;
            if (b == null || b.Length != 4) return "10.10.0.0/24";
            return b[0] + "." + b[1] + "." + b[2] + ".0/24";
        }
    }

    /// <summary>显式端口列表（已去重、排序）。</summary>
    public int[] ExplicitPorts()
    {
        var set = new SortedSet<int>();
        foreach (var part in Ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, out int p) && p > 0 && p <= 65535) set.Add(p);
        }
        return set.ToArray();
    }

    private HashSet<int>? _proxySet;

    /// <summary>该 TCP 端口是否需要先发送 PROXY 协议头（v1）。</summary>
    public bool IsProxyPort(int port)
    {
        if (_proxySet == null)
        {
            var set = new HashSet<int>();
            foreach (var part in ProxyPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (int.TryParse(part, out int p) && p > 0 && p <= 65535) set.Add(p);
            _proxySet = set;
        }
        return _proxySet.Contains(port);
    }

    /// <summary>KeepPorts 解析：返回 "端口|协议" 集合，协议为 tcp/udp/both。</summary>
    public HashSet<string> KeepSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in KeepPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string v = raw;
            if (v.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
                set.Add("tcp:" + v.Substring(4).Trim());
            else if (v.StartsWith("udp:", StringComparison.OrdinalIgnoreCase))
                set.Add("udp:" + v.Substring(4).Trim());
            else
            {
                set.Add("tcp:" + v);
                set.Add("udp:" + v);
            }
        }
        // 隧道端口永远不能被 REDIRECT 掉
        set.Add("tcp:" + Port);
        set.Add("tcp:" + AllPort);
        return set;
    }

    private void LoadFile(string path)
    {
        if (!File.Exists(path)) return;

        int lineNo = 0;
        foreach (var raw in File.ReadAllLines(path))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;

            string key = line.Substring(0, eq).Trim().ToUpperInvariant();
            string val = Unquote(line.Substring(eq + 1).Trim());
            string where = path + ":" + lineNo;

            switch (key)
            {
                case "BIND": case "LISTEN": Bind = val; break;
                case "MODE": Mode = val; break;
                case "TUN_NAME": TunDev = val; break;
                case "TUN_IP": TunIp = val; break;
                case "CLIENT_IP": ClientIp = val; break;
                case "TUN_MTU": TunMtu = ParseInt(val, key, where); break;
                case "PORT": case "TCP_PORT": Port = ParseInt(val, key, where); break;
                case "PORTS": case "TCP_PORTS": Ports = val; break;
                case "ALL_PORT": AllPort = ParseInt(val, key, where); break;
                case "UDP_PORTS": UdpPorts = val; break;
                case "KEEP_PORTS": KeepPorts = val; break;
                case "QUEUE_TIMEOUT": QueueTimeout = ParseInt(val, key, where); break;
                case "PROXY_PORTS": ProxyPorts = val; break;
                case "PSK": PskHex = val; break;
                case "PSK_FILE": PskFile = val; break;
                case "WAN": Wan = val; break;
                case "AUTO_SETUP": AutoSetup = IsOn(val); break;
                case "VERBOSE": Verbose = IsOn(val); break;
            }
        }
    }

    private void ApplyEnv()
    {
        string? E(string n) => Environment.GetEnvironmentVariable(n);

        if (E("IPTUNNEL_BIND") is { Length: > 0 } b) Bind = b;
        if (E("IPTUNNEL_MODE") is { Length: > 0 } m) Mode = m;
        if (E("IPTUNNEL_TUN_NAME") is { Length: > 0 } tn) TunDev = tn;
        if (E("IPTUNNEL_TUN_IP") is { Length: > 0 } ti) TunIp = ti;
        if (E("IPTUNNEL_CLIENT_IP") is { Length: > 0 } ci) ClientIp = ci;
        if (E("IPTUNNEL_TUN_MTU") is { Length: > 0 } tm && int.TryParse(tm, out int tmn)) TunMtu = tmn;
        if (E("IPTUNNEL_PORT") is { Length: > 0 } p && int.TryParse(p, out int pn)) Port = pn;
        if (E("IPTUNNEL_PORTS") is { Length: > 0 } ps) Ports = ps;
        if (E("IPTUNNEL_UDP_PORTS") is { Length: > 0 } up) UdpPorts = up;
        if (E("IPTUNNEL_KEEP_PORTS") is { Length: > 0 } kp) KeepPorts = kp;
        if (E("IPTUNNEL_QUEUE_TIMEOUT") is { Length: > 0 } qt && int.TryParse(qt, out int qn)) QueueTimeout = qn;
        if (E("IPTUNNEL_PROXY_PORTS") is { Length: > 0 } px) ProxyPorts = px;
        if (E("IPTUNNEL_PSK") is { Length: > 0 } k) PskHex = k;
        if (E("IPTUNNEL_PSK_FILE") is { Length: > 0 } pf) PskFile = pf;
        if (E("IPTUNNEL_WAN") is { Length: > 0 } w) Wan = w;
        if (E("IPTUNNEL_AUTO_SETUP") is { Length: > 0 } a) AutoSetup = IsOn(a);
    }

    private void ApplyArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--bind": Bind = Next(args, ref i); break;
                case "--mode": Mode = Next(args, ref i); break;
                case "--tun-name": TunDev = Next(args, ref i); break;
                case "--tun-ip": TunIp = Next(args, ref i); break;
                case "--client-ip": ClientIp = Next(args, ref i); break;
                case "--tun-mtu": TunMtu = ParseInt(Next(args, ref i), "--tun-mtu", "命令行"); break;
                case "--port": Port = ParseInt(Next(args, ref i), "--port", "命令行"); break;
                case "--ports": Ports = Next(args, ref i); break;
                case "--all-port": AllPort = ParseInt(Next(args, ref i), "--all-port", "命令行"); break;
                case "--udp-ports": UdpPorts = Next(args, ref i); break;
                case "--keep-ports": KeepPorts = Next(args, ref i); break;
                case "--queue-timeout": QueueTimeout = ParseInt(Next(args, ref i), "--queue-timeout", "命令行"); break;
                case "--proxy-ports": ProxyPorts = Next(args, ref i); break;
                case "--psk": PskHex = Next(args, ref i); break;
                case "--psk-file": PskFile = Next(args, ref i); break;
                case "--wan": Wan = Next(args, ref i); break;
                case "--config": ConfigFile = Next(args, ref i); break;
                case "--setup-only": SetupOnly = true; break;
                case "--client-config": ClientConfig = true; break;
            case "--diag": Diag = true; break;
                case "--no-auto-setup": AutoSetup = false; break;
                case "--auto-setup": AutoSetup = true; break;
                case "-v": case "--verbose": Verbose = true; break;
                case "-h": case "--help": ShowHelp = true; break;
                default: throw new ArgumentException("未知参数: " + args[i]);
            }
        }
    }

    private static string Next(string[] args, ref int i)
    {
        if (i + 1 >= args.Length) throw new ArgumentException(args[i] + " 缺少参数值");
        return args[++i];
    }

    private static int ParseInt(string v, string key, string where)
    {
        if (int.TryParse(v, out int n)) return n;
        throw new ArgumentException(where + ": " + key + " 不是合法整数: " + v);
    }

    private static bool IsOn(string v) =>
        v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) ||
        v.Equals("yes", StringComparison.OrdinalIgnoreCase) || v.Equals("on", StringComparison.OrdinalIgnoreCase);

    private static string Unquote(string v) =>
        v.Length >= 2 && (v[0] == '"' || v[0] == '\'') && v[^1] == v[0] ? v.Substring(1, v.Length - 2) : v;

    public string BuildClientIni(string pskHex) => String.Join("\n", new[]
    {
        "# ===== iptunnel Windows 客户端配置 =====",
        "# 保存为 iptunnel-client.exe 同目录的 iptunnel-client.ini，改完重新运行即可",
        "server=<服务器公网 IP>",
        "port=" + Port,
        "psk=" + pskHex,
        "",
        "# l3 = 透明隧道（所有程序看到真实来源 IP，需要管理员权限）",
        "# l4 = 反向 TCP 中继（免管理员，但应用看到 127.0.0.1）",
        "mode=" + (L3 ? "l3" : "l4"),
        "",
        "# 本机服务地址（转发的目标），一般保持 127.0.0.1",
        "target=127.0.0.1",
        "",
        "# 同时保持的空闲隧道连接数，决定并发连接上限（8~64）",
        "pool=16",
        "",
        "# 是否打印详细日志",
        "verbose=false",
        ""
    });

    public string BuildConfigFile() => String.Join("\n", new[]
    {
        "# ===== iptunnel 服务端配置（修改后重启服务生效） =====",
        "",
        "# 监听地址与 TCP 隧道端口（阿里云安全组需放行该 TCP 端口）",
        "BIND=" + Bind,
        "PORT=" + Port,
        "",
        "# l4 = 反向 TCP 中继（免驱动，应用看到 127.0.0.1）",
        "# l3 = 透明隧道（Wintun + TUN，所有程序看到真实来源 IP，需管理员）",
        "MODE=" + Mode,
        "",
        "# l3 模式参数（l4 模式忽略）",
        "TUN_NAME=" + TunDev,
        "TUN_IP=" + TunIp,
        "CLIENT_IP=" + ClientIp,
        "TUN_MTU=" + TunMtu,
        "",
        "# all = 转发全部 TCP 端口（除 KEEP_PORTS 外）；也可写 3389,80,443",
        "PORTS=" + Ports,
        "",
        "# all 模式下 iptables REDIRECT 的落地端口，保持默认即可",
        "ALL_PORT=" + AllPort,
        "",
        "# UDP 转发端口（UDP 必须显式列出，例如 53,3478）",
        "UDP_PORTS=" + UdpPorts,
        "",
        "# 空闲隧道用尽时，新连接最多排队等待的秒数",
        "QUEUE_TIMEOUT=" + QueueTimeout,
        "",
        "# 需要真实来源 IP 的 TCP 端口（发送 PROXY 协议 v1 头，仅支持该协议的程序）",
        "# 例如 80,443 配合 Nginx: listen 80 proxy_protocol; real_ip_header proxy_protocol;",
        "PROXY_PORTS=" + ProxyPorts,
        "",
        "# 服务器自身保留、不转发的端口（SSH 必须在内）",
        "# 22 = TCP+UDP 都保留；tcp:22 = 仅 TCP；udp:53 = 仅 UDP",
        "KEEP_PORTS=\"" + KeepPorts + "\"",
        "",
        "# 外网网卡，留空自动探测（多网卡建议显式填写，如 eth0）",
        "WAN=" + Wan,
        "",
        "# 启动时自动下发 iptables/防火墙规则（需要 root）",
        "AUTO_SETUP=" + (AutoSetup ? "true" : "false"),
        "",
        "# 预共享密钥文件（64 位十六进制，与客户端 psk 相同）",
        "PSK_FILE=" + PskFile,
        ""
    });
}