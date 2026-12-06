# iptunnel —— 用阿里云 EIP 反向暴露 Windows 服务

把「阿里云公网 IP:端口」的访问，原样送到你家 Windows 的对应端口。
L3 透明模式下，Windows 上的进程看到的来源 IP 就是访问者的真实公网 IP —— 不是 127.0.0.1，也不是服务器 IP。

- 安装、配置、排错：[USAGE.md](USAGE.md)
- 线协议细节：[PROTOCOL.md](PROTOCOL.md)
- 最初的设计草稿（TAP/UDP 时代，仅存历史价值）：[build/p1.md](build/p1.md)
- 分析对象 NoFRP 的反编译源码在 ../reconstructed/；本工程是独立重写，没有复用其代码。

## 1. 它解决什么问题

家庭宽带和公司网络通常没有公网 IP，服务只能在内网访问。阿里云 ECS 有公网 EIP，但 EIP 是 1:1 NAT 映射在私网 ENI 上，既不能直接配到你家电脑的网卡，也不能让多个 IP 段落到你家。

本工程的做法：

- Windows 客户端**主动**连接服务器（TCP 7000），天然穿透 NAT，不需要家里有公网 IP，也不需要路由器端口映射；
- 服务器把公网入站流量做 DNAT 进隧道，隧道另一端把原始 IP 包写入 Windows 的 Wintun 虚拟网卡；
- Windows 协议栈把它当成一张普通网卡，本机所有服务（远程桌面、HTTP、SMB、游戏服……）不用改代码、不用改监听地址；
- 回程包按访问者地址加 /32 路由送回隧道，服务器 conntrack 还原后从 EIP 发出。

| 目标 | 能否 |
|---|---|
| 外网访问 EIP:端口 = 访问 Windows 对应端口 | 能 |
| Windows 服务看到访问者真实公网 IP | 能（L3，默认） |
| Windows 获得固定内网地址 | 能，10.10.0.2，重启不变 |
| Windows 所有出网流量走服务器 | 不能（入站透明，出站仍直连） |
| 把 EIP 直接配到 Windows 网卡 | 不能，EIP 是 NAT；NoFRP 那种成段独立 IP 在这里不适用 |
| 免管理员运行 | L4 可以；L3 必须管理员（Wintun 驱动） |

## 2. 两种模式

| | L3 透明（默认） | L4 反向中继 |
|---|---|---|
| 原理 | Linux TUN 与 Windows Wintun 之间传原始 IPv4 包 | 每条访问连接单独 ASSIGN，客户端再连 target |
| 应用看到的来源 IP | **访问者真实 IP** | 127.0.0.1，或 PROXY_PORTS 端口的 PROXY 头 |
| 需要管理员 | 是（Wintun） | 否 |
| UDP | 支持（原始 UDP 包） | 支持 UDP_PORTS 显式列出的端口 |
| 任意 TCP 端口 | 支持（PORTS=all） | 支持 |
| ICMP / ping | 否 | 否 |
| 额外依赖 | wintun.dll + 驱动 | 无 |
| 典型场景 | 要真实 IP、要全套服务 | 只做 TCP 转发、免管理员 |

两端 MODE 必须一致，默认 L3。

## 3. 整体架构

~~~text
        互联网  访问 47.x.x.x:5555 / :80
                     │
        ┌────────────▼─────────────┐
        │ 阿里云 ECS (Linux)        │
        │ eth0 172.16.x.x → EIP     │
        │                          │
        │ iptables nat PREROUTING  │
        │   DNAT tcp/udp → 10.10.0.2
        │        │                 │
        │   iptun0 10.10.0.1/24    │
        │   iptunnel-server        │
        └────────┬─────────────────┘
                 │ 单条 TCP:7000
                 │ AES-256-GCM，一条记录一个 IP 包
        ┌────────▼─────────────────┐
        │ Windows                  │
        │ Wintun "IP" 10.10.0.2/24 │
        │ iptunnel-client          │
        │   └── 本机服务 :5555/:80 │
        └──────────────────────────┘
~~~

入站一个连接的处理过程：

1. 访问者连 EIP:5555，包到达 ECS 私网网卡；
2. nat PREROUTING 命中 IPTUNNEL_L3 链，DNAT 把目的地址改成 10.10.0.2:5555；
3. 路由到 iptun0，服务端从 TUN 读到一个完整 IPv4 报文，封成一条 IP 记录；
4. 客户端解出报文，写入 Wintun 网卡；
5. Windows 协议栈把它当成「从网关收到、源地址是访问者 IP」的包，交给监听 5555 的进程；
6. 回程包目的地址是访问者 IP，命中客户端的 /32 路由（下一跳 10.10.0.1），写回 Wintun；
7. 服务端写回 TUN，conntrack 做反向 NAT，再由 MASQUERADE -o wan 把源地址改回 EIP 发出去。

真实 IP 就是这样保住的：DNAT 只改目的地址，源地址全程是访问者地址；只有最后出服务器时才被 SNAT 成 EIP。所以 Windows 程序 accept 到的 peer 地址就是访问者的真实公网 IP，Nginx 的 $remote_addr、IIS 日志、游戏的玩家 IP 都是准的。

### 为什么是 TCP 隧道，而不是 UDP

早期版本用 TAP + UDP，远程桌面会「弹一下密码框就断」。原因是 UDP 在公网丢包后没有重传，而隧道里承载的 TCP 又自己重传，两者叠加会把整条隧道拖死。现在用一条长 TCP 承载所有 IP 包：TCP 负责可靠有序，记录层只做加密与序号校验，远程桌面、HTTP 都稳定。

## 4. 目录结构

~~~text
selfhost/
├─ src/
│  ├─ Shared/            协议常量、记录编解码、AES-GCM 握手（两端共用）
│  ├─ Server/            Linux 服务端
│  │  ├─ Program.cs      主循环、L3/TUN 转发、L4 监听与转发
│  │  ├─ ServerConfig.cs 配置解析（ini，首次运行自动生成）
│  │  ├─ EnvSetup.cs     自动下发 iptables / 防火墙 / MSS / 转发规则
│  │  └─ TunDevice.cs    /dev/net/tun 封装
│  └─ Client/            Windows 客户端
│     ├─ Program.cs      主逻辑、L3/L4、重连、CLI、隐藏控制台
│     ├─ Wintun.cs       Wintun 封装 + /32 回程路由（LRU，上限 1024）
│     ├─ app.manifest    清单要求管理员权限
│     └─ wintun.dll      Wintun 运行库
├─ deploy/
│  ├─ setup-server.sh    一键安装（二进制、配置、规则、systemd）
│  ├─ uninstall-server.sh
│  ├─ server.conf        服务端配置样例
│  ├─ client.ini        客户端配置样例
│  └─ iptunnel-server.service
├─ out/
│  ├─ win/               已编译客户端（GUI 子系统，无窗口）
│  ├─ linux/             已编译服务端（linux-x64 单文件）
│  ├─ probe/  test/      调试与自测小工具
├─ PROTOCOL.md           线协议
├─ USAGE.md              部署与使用手册
└─ README.md             本文件
~~~

## 5. 快速开始

### 5.1 服务端（阿里云 ECS，root）

1. 安全组放行：TCP 7000（隧道端口），以及要暴露的业务端口（如 5555、80、443）。
2. 上传到服务器同一目录（例如 /deploy）：
   - out/linux/iptunnel-server
   - deploy/setup-server.sh
3. 执行：

~~~bash
cd /deploy
sudo bash setup-server.sh
~~~

脚本会：安装二进制到 /usr/local/bin、生成 /etc/iptunnel/psk 与 server.conf（不存在时）、下发 iptables 与防火墙规则、安装并启动 systemd 服务。

4. 检查：

~~~bash
systemctl status iptunnel-server --no-pager
journalctl -u iptunnel-server -n 50 --no-pager
iptunnel-server --diag
~~~

首次运行会打印客户端配置（含 psk）。也可以随时执行 iptunnel-server --client-config 重新打印，直接贴给客户端用。

### 5.2 客户端（Windows，管理员）

1. 把 out/win/iptunnel-client.exe 和 wintun.dll 放到同一目录，例如 C:\iptunnel。
2. 首次运行会在 exe 旁生成 iptunnel-client.ini；把服务端给出的 server、psk 填进去，或直接用服务端打印的整份 ini 覆盖。
3. 以管理员身份启动（L3 需要 Wintun 驱动）：

~~~bat
start "" C:\iptunnel\iptunnel-client.exe
~~~

程序是 GUI 子系统：没有控制台窗口，任务栏也没有条目。首次从普通窗口启动会弹一次 UAC，同意后完全隐藏运行。

4. 开机自启（最高权限，登录后不再弹 UAC）：

~~~powershell
schtasks /Create /TN "iptunnel-client" /TR "C:\iptunnel\iptunnel-client.exe" /SC ONLOGON /RL HIGHEST /F
~~~

### 5.3 验证

- 客户端日志：C:\iptunnel\iptunnel-client.log（UTF-8，5 MB 轮转）。应看到握手成功、模式 L3、收发计数。
- 服务端：journalctl -u iptunnel-server -f，应看到 L3 客户端已连接。
- 外网访问 EIP:5555（远程桌面）和 EIP:80。
- Windows 上 route print 会看到访问者地址的 /32 路由下一跳是 10.10.0.1，这是正常现象。

## 6. 构建

需要 .NET 10 SDK（在 Windows 上即可交叉编译 Linux 版），服务器不需要装 .NET。

~~~powershell
cd E:\1IP\selfhost

# Linux 服务端：自包含、单文件、裁剪、压缩
dotnet publish src\Server\Server.csproj -c Release -o out\linux

# Windows 客户端：同上，另加 GUI 子系统与管理员清单
dotnet publish src\Client\Client.csproj -c Release -o out\win
~~~

产物：

| 文件 | 大小 | 说明 |
|---|---|---|
| out/linux/iptunnel-server | ~13 MB | linux-x64，单文件，无运行时依赖 |
| out/win/iptunnel-client.exe | ~11 MB | win-x64，GUI 子系统，清单要求管理员 |
| out/win/wintun.dll | 418 KB | 必须与 exe 同目录 |

客户端 csproj 的关键设置：OutputType=WinExe（不创建控制台）、ApplicationManifest=app.manifest（requireAdministrator）、PublishSingleFile、PublishTrimmed、EnableCompressionInSingleFile。


## 7. 配置

### 7.1 服务端 /etc/iptunnel/server.conf

| 键 | 默认 | 说明 |
|---|---|---|
| MODE | l3 | l3=透明隧道；l4=反向 TCP 中继。两端必须一致 |
| TUN_NAME | iptun0 | TUN 网卡名 |
| TUN_IP | 10.10.0.1 | 服务端隧道地址 |
| CLIENT_IP | 10.10.0.2 | 客户端隧道地址，必须等于客户端 l3_ip |
| TUN_MTU | 1500 | 隧道 MTU |
| BIND | 0.0.0.0 | 隧道监听地址 |
| PORT | 7000 | 隧道 TCP 端口，安全组要放行 |
| PORTS | all | all=转发全部 TCP 端口（KEEP_PORTS 除外）；也可写 3389,80,443 |
| ALL_PORT | 7100 | all 模式下 iptables REDIRECT 的落地端口，保持默认即可，不需要在安全组放行 |
| UDP_PORTS | 空 | 要转发的 UDP 端口，必须显式列举，如 53,3478；all 模式不包含 UDP |
| QUEUE_TIMEOUT | 60 | 空闲隧道用尽时新连接最多排队秒数 |
| KEEP_PORTS | "22" | 服务器保留、不转发的端口，SSH 必须在内 |
| PROXY_PORTS | 空 | 这些 TCP 端口在转发前先发一行 PROXY v1 头，仅 Nginx/HAProxy 这类认识该协议的程序适用 |
| WAN | 空 | 外网网卡，留空自动探测；多网卡建议显式写 eth0 |
| AUTO_SETUP | true | 启动时自动下发 iptables/防火墙规则，需要 root |
| PSK_FILE | /etc/iptunnel/psk | 预共享密钥文件，64 位十六进制 |

几点说明：

- PORTS=all 会把服务器上除保留端口外的所有 TCP 端口暴露到 Windows，公网扫描噪音很大。只开需要的端口更安全，例如 PORTS=5555,80,443。
- 隧道端口 PORT、ALL_PORT 永远自动排除；KEEP_PORTS 里的端口在 iptables 层直接 RETURN，不会进 7100。
- 改完配置记得 systemctl restart iptunnel-server。

### 7.2 客户端 iptunnel-client.ini

放在 exe 同目录；首次运行自动生成模板。也可以用服务端的 --client-config 直接打印一份填好的。

| 键 | 默认 | 说明 |
|---|---|---|
| server | 必填 | 服务器公网 IP 或域名 |
| port | 7000 | 隧道端口，与服务端 PORT 一致 |
| psk | 必填 | 与服务端 /etc/iptunnel/psk 完全相同的 64 位十六进制 |
| mode | l3 | l3 或 l4，与服务端一致 |
| target | 127.0.0.1 | L4 模式下被访问服务的地址；L3 忽略 |
| pool | 16 | L4 模式常驻空闲隧道数 = 最大同时连接数（1~128）；L3 忽略 |
| l3_ip | 10.10.0.2 | 必须等于服务端 CLIENT_IP |
| l3_gateway | 10.10.0.1 | 必须等于服务端 TUN_IP |
| l3_mtu | 1500 | 隧道 MTU，保持默认 |
| verbose | false | 是否打印详细日志 |

### 7.3 命令行

客户端：

| 参数 | 说明 |
|---|---|
| --config <路径> | 指定 ini，默认 exe 同目录的 iptunnel-client.ini |
| --server / --port / --psk / --target / --pool / --mode | 临时覆盖配置里的单项 |
| --gen | 只生成配置模板后退出 |
| -v, --verbose | 详细日志 |
| --console | 附加到当前控制台或新建控制台，用于看实时日志；默认完全无窗口 |
| --stop | 结束其他正在运行的客户端实例（需管理员） |
| -h, --help | 帮助 |

服务端：

| 参数 | 说明 |
|---|---|
| --config <路径> | 指定配置文件，默认 /etc/iptunnel/server.conf |
| --client-config | 打印一份填好 server/psk 的客户端 ini 后退出 |
| --diag | 打印诊断信息（模式、端口、TUN、iptables、sysctl、监听、WAN） |
| --setup-only | 只下发环境规则然后退出，不启动服务 |
| -v | 详细日志 |

## 8. 服务端实现要点

启动顺序：读配置 → 读或生成 psk → --client-config → --diag → --setup-only → 建 TUN / 监听。

EnvSetup 在 L3 模式下做这些事：

- sysctl net.ipv4.ip_forward=1；
- 清理旧版本遗留（旧的 IPTUNNEL_TCP 链、旧 DNAT 规则），避免和新规则打架；
- 创建或复用 TUN 网卡 iptun0，配置 10.10.0.1/24 与 MTU；
- nat 表建 IPTUNNEL_L3 链，TCP/UDP DNAT 到 CLIENT_IP；
- MASQUERADE：-s 10.10.0.0/24 -o WAN，回程出公网时还原成 EIP；
- FORWARD 的 ACCEPT 规则用 EnsureTopRule 强制插到第 1 条；
- 检测到 ufw 启用时，额外加 ufw route allow（in/out 两个方向）；
- TCPMSS --clamp-mss-to-pmtu -o iptun0，避免大包被黑洞。

### 为什么 FORWARD 必须置顶

ufw 和 Docker 会把 DROP 规则插在 FORWARD 最前面。规则顺序不对时的真实现象是：DNAT 计数器一直在涨，但 iptun0 的 TX 不涨，外网访问超时。这是本工程实际踩过的坑。

EnsureTopRule 的做法是：先用 -C 检查，存在就循环 -D 删除，最后 -I 1 插入，保证 ACCEPT 永远在 DROP 前面。所以服务每次启动都会自动修好顺序，不需要手工 iptables -I。

### L4 模式

- 端口列表模式：为每个 PORTS 建监听；all 模式：在 7100 监听，用 SO_ORIGINAL_DST 取回原始目的端口；
- 来一个连接就从池里取一条空闲隧道发 ASSIGN，等 READY 最多 6 秒，失败换下一条，最多 3 次；
- PROXY_PORTS 里的端口在 READY 之后、搬运数据之前先发一行 PROXY v1 头；
- UDP 按 (源 IP, 源端口) 建独立流，空闲超时释放。

--diag 输出包括：MODE、PORT、PORTS、UDP_PORTS、KEEP_PORTS、TUN 状态与地址、iptables 各链内容、ip_forward、监听端口、WAN 探测结果，排查时先看它。

## 9. 客户端实现要点

- 启动：ConsoleHost.Init（默认不建任何控制台）→ 处理 --stop → 读配置 → 按 mode 走 L4 或 L3。
- L3：
  - 打开或创建 Wintun 网卡 IP（需要管理员），配置 10.10.0.2/24；
  - 设置 MTU 后回读校验，设置失败会退化为 65535 并打警告；
  - 关闭该网卡的 IPv6 绑定；
  - 用 PowerShell 把网卡网络位置设为 Private，避免 Windows 防火墙按「公用网络」拦截入站；
  - 收方向：Wintun.Receive → 一条 IP 记录；发方向：从隧道读 IP 记录 → 按源地址 Ensure 一条 /32 回程路由 → adapter.Send。
- 回程路由：每个访问者地址一条 /32，下一跳 10.10.0.1，用 netsh store=active 添加；LRU 上限 1024，超过就淘汰最久未用的；添加失败只警告一次；退出时不逐条删除（上千条 netsh 会让退出卡几十秒），网卡删除时系统会一起清理。
- 保活：客户端每 15 秒发 PING，60 秒没有任何记录就主动断开重连；任一方向写失败立即销毁整条隧道重连，避免单向假死；重连不重建 Wintun 网卡，已加的路由继续有效。
- 隐藏运行：WinExe 不创建控制台；清单 requireAdministrator 在启动时提权；日志 tee 到 exe 同目录的 iptunnel-client.log（UTF-8，5 MB 轮转，目录不可写时退回 %ProgramData%\iptunnel）；--console 临时开控制台；--stop 结束其他实例。

## 10. 协议摘要

- 握手：客户端 HELLO 56 字节，服务端 ACK 56 字节，HMAC-SHA256(psk, ...) 双向认证；PSK 不上链路，双方用 cnonce/snonce 派生两条方向独立的 AES-256-GCM 密钥；PSK 不一致立即断开。
- 记录：[type:1][len:2 大端][seq:8 大端][密文 len][tag:16]；AAD 绑定版本、类型、session id、seq；单条载荷上限 65535 字节。
- 模式：握手后第一条记录是 MODE（1=L4，2=L3），服务端校验后决定转发方式。
- 类型：1 ASSIGN、2 DATA、3 CLOSE、4 PING、5 PONG、6 READY、7 REJECT、8 UDP、9 IP、10 MODE。
- L3 一个 IPv4 报文一条记录；L4 按 16 KiB 分片；TCP 本身有序，接收端只做序号连续性检查。

完整字段见 [PROTOCOL.md](PROTOCOL.md)。

## 11. 运维

~~~bash
systemctl start   iptunnel-server
systemctl stop    iptunnel-server
systemctl restart iptunnel-server
systemctl status  iptunnel-server --no-pager
journalctl -u iptunnel-server -f
~~~

- 改配置：编辑 /etc/iptunnel/server.conf，然后 restart。
- 升级：上传新二进制 → systemctl stop → install -m 0755 iptunnel-server /usr/local/bin/ → systemctl start；直接重跑 setup-server.sh 也可以，脚本会先停服务再覆盖。
- 卸载：sudo bash uninstall-server.sh（会删服务、二进制、规则；配置目录默认保留）。
- 客户端升级：先 --stop 或任务管理器结束，再覆盖 exe 和 wintun.dll。
- 阿里云安全组：TCP 7000 + 业务端口；ALL_PORT（7100）只在本机回环使用，不需要放行。

## 12. 排错

| 现象 | 检查 | 处理 |
|---|---|---|
| 客户端日志握手失败/连接被断开 | 两端 psk 是否完全一致；PORT 是否一致；安全组是否放行 7000 | 用服务端 --client-config 重新生成 ini 覆盖客户端 |
| 外网连接超时，DNAT 计数在涨 | iptables -S FORWARD 前几条；iptun0 的 TX 是否增长 | 规则被 ufw/Docker 插到后面了，重启服务让 EnsureTopRule 重新置顶；应急可 iptables -I FORWARD 1 -i iptun0 -j ACCEPT |
| 远程桌面弹一下密码框就断 | 是否还在用旧 TAP/UDP 版本 | 换成本工程当前 TCP 隧道版本 |
| Windows 路由表暴涨 | route print 里下一跳 10.10.0.1 的 /32 数量 | 旧客户端没有上限，升级到当前版本（LRU 1024） |
| ping 不通 | L3 不转发 ICMP | 改用 TCP 端口测试，属正常限制 |
| 双击客户端没反应 | 是否已在运行；UAC 是否被拒 | 看 C:\iptunnel\iptunnel-client.log；用 --console 看实时输出 |
| 服务端起不来 | journalctl -u iptunnel-server、iptunnel-server --diag | 看 TUN 是否被占用、是否有 root、iptables 是否可写 |
| 能连上但应用拿不到真实 IP | 是否 L4 模式 | 两端改 MODE=l3 |

## 13. 限制与安全

- L3 同一时刻只允许一个客户端，新连接会顶掉旧连接；隧道断开会中断已建立的转发连接，客户端会自动重连，但已断的连接不会恢复。
- 单条 TCP 承载全部流量，带宽受服务器出口和 TCP 拥塞控制限制；高丢包链路上整体会变慢（TCP-over-TCP 的固有问题）。
- 只转发 IPv4；不转发 ICMP；不转发 IPv6。
- PORTS=all 等于把服务器所有非保留 TCP 端口映射到 Windows，扫描器会持续打进来，建议用端口白名单。
- PSK 是唯一凭据：泄露等于把家里网络端口交出去。不要提交到仓库、不要发群里。
- 服务端需要 root（TUN、iptables），客户端需要管理员（Wintun 驱动）；这是能力要求，不是设计缺陷。
- 阿里云 EIP 是 NAT 映射，本方案不改变「多台机器共享一个 EIP」这一事实。
- 服务器被入侵等于隧道被入侵，按生产服务器标准做加固（SSH 密钥、最小端口、及时更新）。

## 14. 与 NoFRP 的差异

| | NoFRP（IP.exe，分析对象） | 本工程 |
|---|---|---|
| 传输层 | UDP + RC4 自定义报文 | 单条长 TCP + AES-256-GCM v2 记录层 |
| 虚拟网卡 | TAP-Windows | Wintun |
| 服务端 | 原程序配套的闭源服务端 | Linux TUN + iptables，自动配置 |
| 真实 IP | 支持 | 支持（L3 透明） |
| 并发模型 | 多客户端/多 IP | L3 单客户端；L4 连接池 |
| 代码来源 | 反编译参考（../reconstructed/） | 独立重写，无代码复用 |

## 15. 常见问题

**需要家里有公网 IP 吗？**
不需要。客户端主动外连，NAT 后面就能用。

**需要路由器做端口映射吗？**
不需要。

**延迟大概多少？**
比直连多一次「访问者→服务器→家里」的往返，通常 +10~40 ms，取决于服务器和家宽线路。

**为什么任务管理器里会看到两个 iptunnel-client？**
可能是旧的可见版本还在跑，或 UAC 父子进程残留。用 iptunnel-client.exe --stop 清理，再启动一次。

**L4 模式下 Nginx 怎么拿真实 IP？**
把 80/443 加进 PROXY_PORTS，并在 Nginx 配 set_real_ip_from + real_ip_header proxy_protocol；或者直接用 L3。

**支持 UDP 游戏/语音吗？**
L3 支持原始 UDP；L4 需要把端口写进 UDP_PORTS。

**断线了会怎样？**
客户端 60 秒无数据自动重连；重连后新连接正常，旧连接已断。

**日志在哪？**
客户端：exe 同目录 iptunnel-client.log；服务端：journalctl -u iptunnel-server。

---

相关文档：[USAGE.md](USAGE.md)（安装与使用）、[PROTOCOL.md](PROTOCOL.md)（协议）、[build/p1.md](build/p1.md)（历史设计草稿）。
