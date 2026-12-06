using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ip.Tunnel.Server;

/// <summary>v2 环境配置：L4 用 iptables REDIRECT；L3 用 TUN + DNAT + MASQUERADE + 转发。</summary>
internal static class EnvSetup
{
    private const string Chain = "IPTUNNEL_TCP";
    private const string ChainL3 = "IPTUNNEL_L3";

    [DllImport("libc")]
    private static extern uint geteuid();

    public static bool IsRoot
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return false;
            try { return geteuid() == 0; }
            catch { return Environment.UserName == "root"; }
        }
    }

    public static bool Apply(ServerConfig cfg)
    {
        bool ok = true;

        string wan = cfg.Wan?.Trim() ?? "";
        if (wan.Length == 0) wan = DetectWan();

        CleanupV1();

        if (cfg.L3)
        {
            if (wan.Length == 0)
                Console.Error.WriteLine("警告: 未识别到外网网卡，L3 模式的 MASQUERADE/转发规则可能不完整，请设置 WAN=eth0");
            ok &= ApplyL3(cfg, wan);
        }
        else if (cfg.AllMode)
        {
            RemoveL3(cfg, wan);
            if (wan.Length == 0)
                Console.WriteLine("警告: 未识别到外网网卡，REDIRECT 将匹配所有入站网卡（如异常请设置 WAN=eth0）");
            ok &= ApplyRedirect(cfg, wan);
        }
        else
        {
            RemoveL3(cfg, wan);
            ok &= RemoveRedirect(wan);
        }

        SetupFirewall(cfg);
        return ok;
    }

    private static bool ApplyRedirect(ServerConfig cfg, string wan)
    {
        bool ok = true;

        Run("iptables", "-t", "nat", "-N", Chain);          // 已存在会失败，忽略
        if (!Run("iptables", "-t", "nat", "-F", Chain).Ok)
        {
            Console.Error.WriteLine("iptables 不可用或 nat 表不可写");
            return false;
        }

        foreach (var keep in cfg.KeepSet())
        {
            if (!keep.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) continue;
            string port = keep.Substring(4);
            if (!int.TryParse(port, out int p)) continue;
            ok &= Run("iptables", "-t", "nat", "-A", Chain,
                      "-p", "tcp", "--dport", p.ToString(), "-j", "RETURN").Ok;
        }

        ok &= Run("iptables", "-t", "nat", "-A", Chain,
                  "-p", "tcp", "-j", "REDIRECT", "--to-ports", cfg.AllPort.ToString()).Ok;

        // 先清掉旧跳转，再插到 PREROUTING 最前面
        for (int i = 0; i < 20 && TryDeleteJump(wan); i++) { }
        if (wan.Length > 0)
            for (int i = 0; i < 20 && TryDeleteJump(""); i++) { }

        var args = new List<string> { "-t", "nat", "-I", "PREROUTING", "1" };
        if (wan.Length > 0) { args.Add("-i"); args.Add(wan); }
        args.Add("-j"); args.Add(Chain);
        ok &= Run("iptables", args.ToArray()).Ok;

        Console.WriteLine("全端口模式: 入站 TCP -> REDIRECT :" + cfg.AllPort +
                          "，保留端口 " + cfg.KeepPorts);
        return ok;
    }

    private static bool TryDeleteJump(string wan)
    {
        var args = new List<string> { "-t", "nat", "-D", "PREROUTING" };
        if (wan.Length > 0) { args.Add("-i"); args.Add(wan); }
        args.Add("-j"); args.Add(Chain);
        return Run("iptables", args.ToArray()).Ok;
    }

    private static bool RemoveRedirect(string wan)
    {
        for (int i = 0; i < 20 && TryDeleteJump(wan); i++) { }
        for (int i = 0; i < 20 && TryDeleteJump(""); i++) { }
        Run("iptables", "-t", "nat", "-F", Chain);
        Run("iptables", "-t", "nat", "-X", Chain);
        return true;
    }

    /// <summary>清理 v1（TAP + DNAT）遗留，便于原地升级。</summary>
    private static void CleanupV1()
    {
        for (int i = 0; i < 10; i++)
            if (!Run("iptables", "-t", "nat", "-D", "PREROUTING", "-j", "IPTUNNEL").Ok) break;

        Run("iptables", "-t", "nat", "-F", "IPTUNNEL");
        Run("iptables", "-t", "nat", "-X", "IPTUNNEL");
        Run("iptables", "-t", "mangle", "-F", "IPTUNNEL");
        Run("iptables", "-t", "mangle", "-X", "IPTUNNEL");
        Run("ip", "link", "del", "tap0");
    }

    private static bool EnsureTun(ServerConfig cfg)
    {
        if (!Run("ip", "link", "show", cfg.TunDev).Ok)
        {
            if (!Run("ip", "tuntap", "add", "dev", cfg.TunDev, "mode", "tun").Ok)
            {
                Console.Error.WriteLine("无法创建 TUN 网卡 " + cfg.TunDev + "（内核无 tun 模块？）");
                return false;
            }
        }

        bool ok = Run("ip", "addr", "replace", cfg.TunIp + "/24", "dev", cfg.TunDev).Ok;
        ok &= Run("ip", "link", "set", "dev", cfg.TunDev, "up", "mtu", cfg.TunMtu.ToString()).Ok;
        if (!ok) Console.Error.WriteLine("配置 TUN 地址/MTU 失败");
        return ok;
    }

    /// <summary>L3：TUN + 入站 DNAT 到客户端 + 客户端出站 MASQUERADE + 转发放行 + MSS 钳制。</summary>
    private static bool ApplyL3(ServerConfig cfg, string wan)
    {
        bool ok = true;

        ok &= Run("sysctl", "-w", "net.ipv4.ip_forward=1").Ok;
        RemoveRedirect(wan); // L3 下清掉旧的全端口 REDIRECT 跳转，避免保留端口被二次劫持
        ok &= EnsureTun(cfg);

        Run("iptables", "-t", "nat", "-N", ChainL3);
        if (!Run("iptables", "-t", "nat", "-F", ChainL3).Ok)
        {
            Console.Error.WriteLine("iptables nat 表不可写");
            return false;
        }

        // 链首先排除本机回环和隧道自身进来的报文，
        // 这样后面就可以不限制入网卡地挂 DNAT（WAN 探测错也不会整条失效）。
        Run("iptables", "-t", "nat", "-A", ChainL3, "-i", "lo", "-j", "RETURN");
        Run("iptables", "-t", "nat", "-A", ChainL3, "-i", cfg.TunDev, "-j", "RETURN");

        foreach (var keep in cfg.KeepSet())
        {
            int colon = keep.IndexOf(':');
            if (colon <= 0) continue;
            string proto = keep.Substring(0, colon);
            string port = keep.Substring(colon + 1);
            if (!int.TryParse(port, out int p)) continue;
            Run("iptables", "-t", "nat", "-A", ChainL3,
                "-p", proto, "--dport", p.ToString(), "-j", "RETURN");
        }

        if (cfg.AllMode)
        {
            ok &= Run("iptables", "-t", "nat", "-A", ChainL3,
                      "-p", "tcp", "-j", "DNAT", "--to-destination", cfg.ClientIp).Ok;
            ok &= Run("iptables", "-t", "nat", "-A", ChainL3,
                      "-p", "udp", "-j", "DNAT", "--to-destination", cfg.ClientIp).Ok;
        }
        else
        {
            foreach (int p in cfg.ExplicitPorts())
                ok &= Run("iptables", "-t", "nat", "-A", ChainL3, "-p", "tcp", "--dport", p.ToString(),
                          "-j", "DNAT", "--to-destination", cfg.ClientIp).Ok;
            foreach (var part in cfg.UdpPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (int.TryParse(part, out int p))
                    ok &= Run("iptables", "-t", "nat", "-A", ChainL3, "-p", "udp", "--dport", p.ToString(),
                              "-j", "DNAT", "--to-destination", cfg.ClientIp).Ok;
        }

        for (int i = 0; i < 20 && TryDeleteJump3(wan); i++) { }
        if (wan.Length > 0)
            for (int i = 0; i < 20 && TryDeleteJump3(""); i++) { }

        // 不限制入网卡，任何入站接口都能命中 DNAT；隧道回程由链首 -i <tun> RETURN 挡住。
        ok &= Run("iptables", "-t", "nat", "-I", "PREROUTING", "1", "-j", ChainL3).Ok;
        if (!Run("iptables", "-t", "nat", "-C", "PREROUTING", "-j", ChainL3).Ok)
            Console.Error.WriteLine("警告: PREROUTING 跳转校验失败，DNAT 未生效！");

        // 客户端主动发起的流量（访客 /32 走隧道时可能触发）做源地址转换
        var masq = new List<string> { "-t", "nat", "POSTROUTING", "-s", cfg.TunSubnet };
        if (wan.Length > 0) { masq.Add("-o"); masq.Add(wan); }
        masq.Add("-j"); masq.Add("MASQUERADE");
        ok &= EnsureRule(masq.ToArray());

        // 转发放行必须真正排在最前面：ufw / Docker 会在启动后把它们的链插到 FORWARD 开头，
        // 若我们的规则只是"存在于链中"，就会被挤到 ufw 的 DROP 之后，表现为 DNAT 计数在涨、
        // TUN 却收不到包。这里先删除同规则再插回第 1 位，确保重启/防火墙重载后仍然生效。
        ok &= EnsureTopRule("FORWARD", "-I", "1", "-i", cfg.TunDev, "-j", "ACCEPT");
        ok &= EnsureTopRule("FORWARD", "-I", "1", "-o", cfg.TunDev, "-j", "ACCEPT");
        AddUfwRouteRules(cfg, wan);

        ok &= EnsureRule("-t", "mangle", "FORWARD", "-o", cfg.TunDev, "-p", "tcp",
                         "--tcp-flags", "SYN,RST", "SYN", "-j", "TCPMSS", "--clamp-mss-to-pmtu");

        if (Run("firewall-cmd", "--state").Ok)
            Console.Error.WriteLine("警告: firewalld 正在运行，它可能在 DNAT 之前就把转发流量丢掉；" +
                                    "入站不通时执行 systemctl disable --now firewalld 再试。");

        Console.WriteLine("L3 透明模式: 入站 " + (cfg.AllMode ? "TCP+UDP 全端口" : cfg.Ports) +
                          " -> DNAT " + cfg.ClientIp + "，隧道 " + cfg.TunDev + " " + cfg.TunIp + "/24 MTU " + cfg.TunMtu +
                          "，WAN " + (wan.Length > 0 ? wan : "(自动)"));
        return ok;
    }

    /// <summary>-C 存在则跳过，否则 -A/insert 前带 -I 1 的规则用 -C 判断。</summary>
    private static bool EnsureRule(params string[] rule)
    {
        var check = new List<string>(rule);
        int insertAt = check.IndexOf("-I");
        var test = new List<string>(rule);
        if (insertAt >= 0)
        {
            test.RemoveRange(insertAt, 2);
            test.Insert(insertAt, "-C");
        }
        if (Run("iptables", test.ToArray()).Ok) return true;
        return Run("iptables", rule).Ok;
    }

    /// <summary>
    /// 把规则从链中彻底删除后重新插入第 1 位。
    /// ufw/Docker 在服务启动后会把自带链插到 FORWARD 最前面，仅用 -C 判断"已存在"会让
    /// 我们的 ACCEPT 永远排在它们的 DROP 之后；必须强制置顶。
    /// </summary>
    private static bool EnsureTopRule(params string[] rule)
    {
        var match = new List<string>(rule);
        int insertAt = match.IndexOf("-I");
        if (insertAt < 0) return EnsureRule(rule);

        match.RemoveRange(insertAt, 2);
        match.Insert(insertAt, "-C");

        for (int i = 0; i < 8 && Run("iptables", match.ToArray()).Ok; i++)
        {
            var del = new List<string>(match);
            del[insertAt] = "-D";
            if (!Run("iptables", del.ToArray()).Ok) break;
        }
        return Run("iptables", rule).Ok;
    }

    /// <summary>ufw 启用时额外写入 route 规则：它们位于 ufw-user-forward，防火墙重载后依然放行隧道转发。</summary>
    private static void AddUfwRouteRules(ServerConfig cfg, string wan)
    {
        var st = Run("ufw", "status");
        if (!st.Ok || !st.Out.Contains("Status: active", StringComparison.OrdinalIgnoreCase)) return;

        if (wan.Length > 0)
        {
            Run("ufw", "route", "allow", "in", "on", wan, "out", "on", cfg.TunDev);
            Run("ufw", "route", "allow", "in", "on", cfg.TunDev, "out", "on", wan);
        }
        else
        {
            Run("ufw", "route", "allow", "in", "on", cfg.TunDev);
            Run("ufw", "route", "allow", "out", "on", cfg.TunDev);
        }
        Console.WriteLine("ufw 已启用: 已添加 " + cfg.TunDev + " 双向转发路由规则（ufw route allow）");
    }

    private static void RemoveL3(ServerConfig cfg, string wan)
    {
        for (int i = 0; i < 20 && TryDeleteJump3(wan); i++) { }
        for (int i = 0; i < 20 && TryDeleteJump3(""); i++) { }
        Run("iptables", "-t", "nat", "-F", ChainL3);
        Run("iptables", "-t", "nat", "-X", ChainL3);

        for (int i = 0; i < 5; i++)
        {
            var del = new List<string> { "-t", "nat", "-D", "POSTROUTING", "-s", cfg.TunSubnet };
            if (wan.Length > 0) { del.Add("-o"); del.Add(wan); }
            del.Add("-j"); del.Add("MASQUERADE");
            if (!Run("iptables", del.ToArray()).Ok) break;
        }

        for (int i = 0; i < 10; i++)
            if (!Run("iptables", "FORWARD", "-D", "-i", cfg.TunDev, "-j", "ACCEPT").Ok) break;

        for (int i = 0; i < 10; i++)
            if (!Run("iptables", "FORWARD", "-D", "-o", cfg.TunDev, "-j", "ACCEPT").Ok) break;

        for (int i = 0; i < 5; i++)
        {
            if (!Run("iptables", "-t", "mangle", "-D", "FORWARD", "-o", cfg.TunDev, "-p", "tcp",
                     "--tcp-flags", "SYN,RST", "SYN", "-j", "TCPMSS", "--clamp-mss-to-pmtu").Ok)
                break;
        }

        Run("ip", "link", "del", cfg.TunDev);

        SetupFirewall(cfg);
    }

    private static bool TryDeleteJump3(string wan)
    {
        var args = new List<string> { "-t", "nat", "-D", "PREROUTING" };
        if (wan.Length > 0) { args.Add("-i"); args.Add(wan); }
        args.Add("-j"); args.Add(ChainL3);
        return Run("iptables", args.ToArray()).Ok;
    }

    private static void SetupFirewall(ServerConfig cfg)
    {
        if (cfg.L3)
        {
            var l3ports = new List<string> { cfg.Port + "/tcp" };
            if (!cfg.AllMode) foreach (int p in cfg.ExplicitPorts()) l3ports.Add(p + "/tcp");
            foreach (var part in cfg.UdpPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (int.TryParse(part, out int up)) l3ports.Add(up + "/udp");
            OpenFirewall(l3ports);
            return;
        }

        var ports = new List<string> { cfg.Port + "/tcp" };
        if (cfg.AllMode)
        {
            ports.Add(cfg.AllPort + "/tcp");
        }
        else
        {
            foreach (int p in cfg.ExplicitPorts()) ports.Add(p + "/tcp");
        }

        foreach (var part in cfg.UdpPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(part, out int p)) ports.Add(p + "/udp");

        OpenFirewall(ports);
    }

    private static void OpenFirewall(List<string> ports)
    {
        if (Run("firewall-cmd", "--state").Ok)
        {
            foreach (var p in ports)
                Run("firewall-cmd", "--permanent", "--add-port=" + p);
            Run("firewall-cmd", "--reload");
            Console.WriteLine("firewalld 已放行: " + string.Join(" ", ports));
        }
        else if (Run("ufw", "status").Out.Contains("Status: active", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var p in ports) Run("ufw", "allow", p.Replace("/tcp", "").Replace("/udp", "") + "/" + (p.EndsWith("/udp") ? "udp" : "tcp"));
            Console.WriteLine("ufw 已放行: " + string.Join(" ", ports));
        }
    }

    internal static string DetectWan()
    {
        var r = Run("ip", "-4", "route", "show", "default");
        if (!r.Ok) return "";
        int i = r.Out.IndexOf("dev ", StringComparison.Ordinal);
        if (i < 0) return "";
        string rest = r.Out.Substring(i + 4).Trim();
        int sp = rest.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
        return sp < 0 ? rest : rest.Substring(0, sp);
    }

    private readonly record struct Result(bool Ok, string Out, string Err);

    private static Result Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi);
            if (p == null) return new Result(false, "", "无法启动 " + exe);

            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return new Result(p.ExitCode == 0, stdout, stderr);
        }
        catch (Exception ex)
        {
            return new Result(false, "", ex.Message);
        }
    }
}
