# iptunnel 使用文档

把「阿里云等 VPS 的公网 IP:端口」反向转发到家里 / 公司 Windows 电脑上运行的服务（远程桌面、网站、游戏服务器、SSH 等）。

- **服务端**：Linux（root 运行），安装脚本自动完成 iptables、防火墙、密钥、systemd 配置
- **客户端**：Windows；默认 L3 透明模式（Wintun 虚拟网卡 + 管理员权限 + wintun.dll），仅需普通权限时可用 L4 模式（不改网卡、应用看到 127.0.0.1），首次运行自动生成配置文件
- **加密**：AES-256-GCM，预共享密钥（PSK）握手，公网只看到一条加密 TCP 流

~~~text
 访问者                     阿里云 ECS                      你的 Windows
 ------                    ----------                      -----------
 mstsc 1.2.3.4:3389  -->  :3389 --+
 浏览器 :80          -->  :80    --+--> 隧道(已加密) --> iptunnel-client --> 127.0.0.1:3389
 ssh :2222           -->  :2222 --+        :7000           (主动外连, 无需公网 IP)
~~~

原理：Windows 客户端预先建立 N 条到服务器 :7000 的加密 TCP 连接（连接池）并保持空闲；服务器收到公网访问时，取一条空闲连接下发「转发某端口」指令，客户端再连本机对应端口，双向搬运数据。全程是面向连接的 TCP，因此远程桌面这类长连接可以稳定保持。

---

## 1. 产物与目录

~~~text
selfhost/
  out/linux/iptunnel-server     Linux 服务端（自包含单文件, x64）
  out/win/iptunnel-client.exe   Windows 客户端（自包含单文件, x64）
  deploy/
    setup-server.sh             服务端一键安装脚本
    uninstall-server.sh         服务端卸载脚本
    iptunnel-server.service     systemd 单元（脚本也会自动写入）
    server.conf                 服务端配置样例
    client.ini                  客户端配置样例
  src/                          源码（Shared / Server / Client）
  PROTOCOL.md                   协议说明
~~~

---

## 2. Linux 服务端安装

### 2.1 上传文件

把 iptunnel-server 和 deploy/ 目录放到服务器同一目录，例如 /deploy：

~~~text
/deploy/iptunnel-server
/deploy/setup-server.sh
/deploy/uninstall-server.sh
~~~

### 2.2 开放阿里云安全组

控制台 -> 实例 -> 安全组 -> 入方向，添加：

| 端口 | 协议 | 用途 |
|---|---|---|
| 7000 | TCP | 隧道端口，客户端主动外连（必开） |
| 3389 | TCP | 远程桌面（示例，按需） |
| 80 / 443 | TCP | 网站（示例，按需） |
| 3478 | UDP | 需要 UDP 的服务（示例，按需） |

> 全端口模式只在本机 iptables 做重定向/DNAT，**安全组仍需逐个放行你真正要用的端口**。不要图省事开「全部端口」，那等于把 Windows 上的所有服务都暴露到公网。
>
> L3 透明模式（MODE=l3）下，公网 TCP 和 UDP 都可以转发（含真实 IP），安全组按同样规则放行即可；ICMP（ping）不会转发。

### 2.3 一键安装

~~~bash
cd /deploy
sudo bash setup-server.sh
~~~

脚本依次完成：

| 步骤 | 内容 |
|---|---|
| 1 | 安装二进制到 /usr/local/bin/iptunnel-server，创建 /etc/iptunnel |
| 2 | 检测旧版 TAP 配置并备份为 server.conf.v1.bak.时间戳，避免新旧混用 |
| 3 | 执行 iptunnel-server --setup-only：写入 iptables 规则（L4 为 IPTUNNEL_TCP，L3 为 TUN+DNAT）、放行防火墙、首次生成 server.conf 与 psk |
| 4 | 写入并启动 iptunnel-server.service（开机自启、崩溃自动重启） |
| 5 | 打印可直接使用的 Windows 客户端配置（含公网 IP 与 PSK） |

安装结束会输出：

~~~text
==================== Windows 客户端配置 ====================
server=1.2.3.4
port=7000
psk=6f1c...（64 位十六进制）
mode=l3
target=127.0.0.1
pool=16
verbose=false
===========================================================
~~~

脚本可重复执行，规则先清空再重建，不会叠加。

### 2.4 服务端配置 /etc/iptunnel/server.conf

修改后 systemctl restart iptunnel-server 生效。

| 键 | 默认 | 说明 |
|---|---|---|
| MODE | l3 | 工作模式：l3=透明隧道（真实 IP，需 Windows 管理员）；l4=反向 TCP 中继。两端必须一致 |
| BIND | 0.0.0.0 | 监听地址 |
| PORT | 7000 | 隧道 TCP 端口，需在安全组放行 |
| TUN_NAME | iptun0 | L3 模式的服务端 TUN 网卡名 |
| TUN_IP | 10.10.0.1 | L3 模式服务端隧道地址（/24） |
| CLIENT_IP | 10.10.0.2 | L3 模式客户端隧道地址，必须与客户端 l3_ip 相同 |
| TUN_MTU | 1500 | L3 模式隧道内层 MTU |
| PORTS | all | all = 转发全部 TCP 端口；也可写 3389,80,443 |
| ALL_PORT | 7100 | 全端口模式下 iptables REDIRECT 的落地端口，保持默认 |
| UDP_PORTS | 空 | 需要转发的 UDP 端口，例如 53,3478（UDP 必须显式列出） |
| QUEUE_TIMEOUT | 60 | 连接池用尽时新连接排队等待的秒数 |
| KEEP_PORTS | 22 | 服务器自身保留、不转发的端口。22=TCP+UDP；tcp:22=仅 TCP；udp:53=仅 UDP |
| PROXY_PORTS | 空 | 需要真实来源 IP 的 TCP 端口，发送 PROXY 协议 v1 头（仅支持该协议的程序，如 Nginx/HAProxy） |
| WAN | 空 | 外网网卡，留空自动探测（多网卡机器建议写 eth0） |
| AUTO_SETUP | true | 启动时自动下发 iptables / 防火墙规则 |
| PSK_FILE | /etc/iptunnel/psk | 密钥文件，64 位十六进制 |

KEEP_PORTS 里必须保留 SSH 端口（默认 22），否则你把自己锁在门外。隧道端口和 ALL_PORT 由程序自动排除，不用手写。

L3 模式下 PORTS/UDP_PORTS 的语义不变（all = 全部 TCP 和 UDP），但转发方式改为 DNAT 到客户端隧道地址，应用拿到的是真实来源 IP。

### 2.5 常用命令

~~~bash
systemctl status iptunnel-server        # 状态
journalctl -u iptunnel-server -f        # 实时日志
systemctl restart iptunnel-server       # 改配置后重启
iptunnel-server --client-config         # 重新打印客户端 ini（含当前 PSK）
iptunnel-server --setup-only            # 只重下发 iptables/防火墙，不启动服务
iptunnel-server -v                      # 前台详细日志调试
~~~

查看规则是否生效：

~~~bash
iptables -t nat -L IPTUNNEL_TCP -n -v          # L4
iptables -t nat -L IPTUNNEL_L3 -n -v           # L3
ip -4 addr show iptun0                         # L3 隧道网卡
ss -ltnp | grep -E '7000|7100'
~~~

---

## 3. Windows 客户端

### 3.1 部署

1. 把 iptunnel-client.exe 和 wintun.dll（l3 模式必需）放到同一目录，例如 C:/iptunnel/
2. 在同目录新建 iptunnel-client.ini，内容用安装脚本打印的那一段
3. 双击 iptunnel-client.exe，看到下面的输出即连接成功：

~~~text
iptunnel 客户端
  服务端    1.2.3.4:7000
  模式      L3 透明隧道（真实来源 IP）
  配置文件  C:/iptunnel/iptunnel-client.ini

L3 网卡就绪: IP 10.10.0.2/24  MTU 1500  （任务管理器里显示为 IP）
[19:20:01] L3 通道已连接 1.2.3.4:7000
~~~

l3 模式会自动弹出 UAC 提权，虚拟网卡名为 **IP**（任务管理器 → 性能 → 以太网 里显示为 IP）；l4 模式输出的是「模式 L4 反向中继 / 转发目标 / 连接池」，应用看到 127.0.0.1。

没有 ini 时直接双击，程序会在同目录生成模板并提示填写，填好再运行即可。模板默认 mode=l3，想免管理员就改成 mode=l4。

### 3.2 配置项

| 键 | 默认 | 说明 |
|---|---|---|
| server | 必填 | 服务器公网 IP 或域名 |
| port | 7000 | 隧道端口，与服务端 PORT 一致 |
| psk | 必填 | 与服务端 /etc/iptunnel/psk 完全相同的 64 位十六进制 |
| mode | l3 | l3=透明隧道（真实 IP，需管理员 + wintun.dll）；l4=反向中继（免管理员） |
| target | 127.0.0.1 | l4 模式下被访问服务的地址；l3 忽略 |
| pool | 16 | l4 模式常驻空闲隧道数 = 最大同时连接数（1~128）；l3 忽略 |
| l3_ip | 10.10.0.2 | l3 模式本机隧道地址，必须等于服务端 CLIENT_IP |
| l3_gateway | 10.10.0.1 | l3 模式网关，等于服务端 TUN_IP |
| l3_mtu | 1500 | l3 模式隧道 MTU，保持默认 |
| verbose | false | 是否打印详细日志 |

pool 就是并发上限：开 1 个远程桌面只用 1 条；一个网页通常同时占 6 条左右。远程桌面 + 网站 + 其他服务共用，建议 16~32；多人使用或高并发网站调到 64。

### 3.3 开机自启

客户端是 GUI 子系统（无窗口），且程序清单要求管理员权限，因此推荐用「任务计划程序」以最高权限启动，登录后静默运行、不再弹 UAC：

~~~powershell
schtasks /Create /TN "iptunnel-client" /TR "C:\iptunnel\iptunnel-client.exe" /SC ONLOGON /RL HIGHEST /F
~~~

删除自启：`schtasks /Delete /TN "iptunnel-client" /F`

> 不要把快捷方式放进启动文件夹：那里启动会弹 UAC，且默认拿不到管理员权限，而 L3 模式必须管理员才能打开 Wintun 网卡。

### 3.4 后台运行（无窗口、无任务栏条目）

客户端已编译为 **GUI 子系统**：启动后没有控制台窗口，任务栏也不会出现任何条目，`start /min` 与直接双击效果一样。L3 需要管理员权限，所以第一次从普通窗口启动会弹一次 UAC，同意后即完全隐藏运行：

~~~bat
start "" "C:\iptunnel\iptunnel-client.exe"
~~~

- 日志：exe 同目录的 `iptunnel-client.log`（UTF-8，超过 5 MB 自动轮转为 `.1`），无窗口也能查问题。
- 实时看日志：`iptunnel-client.exe --console`（附加到当前控制台，或新开一个）。
- 停止：`iptunnel-client.exe --stop`（需管理员），或在任务管理器结束 `iptunnel-client.exe`。
- 想彻底免 UAC 且开机即后台运行，用上面的计划任务（`/RL HIGHEST`）。

---

## 4. 访问示例

假设服务器公网 IP 为 1.2.3.4，Windows 上：

| 服务 | Windows 本机 | 访问方式 |
|---|---|---|
| 远程桌面 | 3389 已监听 | mstsc -> 1.2.3.4 |
| 网站 | IIS/Nginx 监听 80 | http://1.2.3.4/ |
| SSH（Windows OpenSSH） | 22 | ssh user@1.2.3.4 （注意服务端 22 被 KEEP，需改用别的公网端口，见下） |
| 游戏 / 自建服务 | 例如 25565 | 1.2.3.4:25565 |

服务端 22 被保留给 SSH，所以不能用公网 22 转发到 Windows。要转发 Windows 的 SSH，改成：

~~~ini
PORTS=2222
KEEP_PORTS="22"
~~~

然后 ssh -p 2222 user@1.2.3.4，安全组放行 TCP 2222。

UDP 服务（DNS、游戏、语音）必须在 UDP_PORTS 显式列出，例如：

~~~ini
UDP_PORTS=53,3478,27015
~~~

---

## 5. 限制与说明

1. **并发 = pool**。空闲隧道用完时，新连接会在服务端排队（默认最多 60 秒），等有连接释放再接上。网页这类短连接没有感知；如果经常排队，调大 pool。
2. **全端口模式只覆盖 TCP**。UDP 需要显式配置，因为无法像 TCP 那样用 SO_ORIGINAL_DST 可靠还原目标端口。
3. **真实来源 IP**：默认拿不到。服务端终结了公网 TCP，客户端再从本机连目标，应用看到的对端是 127.0.0.1。这是 L4 中继的固有属性。
   - 网站/反向代理：配 PROXY_PORTS=80,443，程序会先发一行 PROXY 协议 v1 头（PROXY TCP4 真实IP ...），Nginx 用 listen 80 proxy_protocol; + real_ip_header proxy_protocol; 即可拿到真实 IP，再传给后端。
   - 远程桌面/IIS/游戏等不支持 PROXY 协议的程序：除非改回 L3 透明隧道（Wintun + 管理员 + 客户端路由改造，即 NoFRP 的原理），否则拿不到。详见第 5 节末尾。
4. 客户端的 pool 条连接全部由 Windows 主动外连，所以家里没有公网 IP、没有端口映射也能用。
5. 一条隧道同时只承载一个访问连接，隔离性好；单条隧道断开会自动重连，不影响其他连接。

### 5.1 两种模式怎么选

| | L4 反向中继（默认轻量） | L3 透明隧道（真实 IP） |
|---|---|---|
| 应用看到的来源 IP | 127.0.0.1（或 PROXY 头里的真实 IP） | **真实公网 IP** |
| Windows 管理员权限 | 不需要 | 需要（UAC 提权） |
| 额外文件 | 无 | wintun.dll |
| 支持协议 | TCP（+ 显式配置的 UDP） | TCP + UDP 全端口 |
| 单连接隔离 | 每条连接独立隧道，断开不影响其他 | 一条隧道承载全部，断线全部重连 |
| 客户端上网 | 完全不受影响 | 完全不受影响（只加访客 /32 路由，不改默认路由） |
| 断线影响 | 只断当前连接 | 所有转发中的连接一起断（RDP 会掉线重连） |

L4 是应用层字节流中继：服务端终结公网 TCP，客户端再从本机连目标，所以对端必然是 127.0.0.1；真实 IP 只能靠 PROXY 协议交给支持它的程序（Nginx/HAProxy）。

L3 是 IP 层透明转发：服务端 TUN 收到原始 IP 包（DNAT 后目的地址改为 10.10.0.2），经 TCP 长连接送到 Windows 的 Wintun 网卡，包原样进入 Windows 协议栈，应用的 accept() 直接看到访客公网 IP；回程包按访客 /32 路由回到隧道，服务端 conntrack 还原地址后发出。

L3 没有采用“客户端默认路由指向隧道”的做法：只给每个访客 IP 加一条 /32 路由，所以客户端自己的上网、局域网访问完全不受影响，也不会把客户端流量绕到服务器。代价是服务端必须做 DNAT（依赖 conntrack），且只支持一个 L3 客户端。

### 5.2 L3 透明模式（真实 IP）配置步骤

1. 服务端 /etc/iptunnel/server.conf：

~~~ini
MODE=l3
PORTS=all
UDP_PORTS=
CLIENT_IP=10.10.0.2
TUN_IP=10.10.0.1
~~~

   PORTS=all 时 TCP+UDP 全部转发（KEEP_PORTS 除外）。也可以写 PORTS=3389,80,443 + UDP_PORTS=3478 只转发指定端口。

2. 重启并确认：

~~~bash
systemctl restart iptunnel-server
ip -4 addr show iptun0
iptables -t nat -L IPTUNNEL_L3 -n -v
~~~

3. Windows 客户端 iptunnel-client.ini：

~~~ini
server=1.2.3.4
port=7000
psk=...（与服务端相同）
mode=l3
l3_ip=10.10.0.2
l3_gateway=10.10.0.1
l3_mtu=1500
~~~

4. 双击 iptunnel-client.exe（或右键以管理员身份运行），确认输出“L3 通道已连接”。

5. 从外网访问 1.2.3.4:3389 / :80，然后在 Windows 上验证真实 IP：

~~~powershell
# 远程桌面连接建立后，看 3389 的已建立连接，对端应为访客公网 IP
netstat -ano | findstr :3389
# 查看为访客自动添加的回程路由
route print 10.10.0.0
~~~

   也可以让被访问的服务自己记录来源地址（IIS 日志、游戏服务器日志等）。

L3 注意事项：

- 需要管理员权限 + wintun.dll（与 exe 同目录）。wintun.dll 缺失时程序会提示。
- 服务端必须有 root、net.ipv4.ip_forward=1、TUN 设备（/dev/net/tun）。AUTO_SETUP=true 时自动完成；关掉自动配置就要自己建 TUN 和 iptables 规则。
- 阿里云安全组仍要按端口放行；ICMP 不转发，ping EIP 由服务器自己回应。
- 隧道断开时所有转发连接一起断；客户端会自动重连，重连后新连接恢复，旧连接需要应用自己重试（RDP 客户端会自动重连）。
- 同一时间只支持一个 L3 客户端。
- 服务端 conntrack 表在流量大时需要关注：sysctl net.netfilter.nf_conntrack_count。

### 5.3 Nginx 获取真实 IP 示例（L4 + PROXY）

### 5.2 Nginx 获取真实 IP 示例

~~~ini
# server.conf
PORTS=80,443
PROXY_PORTS=80,443
~~~

~~~nginx
# nginx.conf
set_real_ip_from 127.0.0.1;
real_ip_header proxy_protocol;

server {
    listen 80 proxy_protocol;
    server_name _;
    location / {
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_pass http://127.0.0.1:8080;
    }
}
~~~

注意：PROXY_PORTS 里的端口，目标程序必须支持 PROXY 协议；连 IIS、RDP 这类程序会被多出来的第一行数据破坏。

---

## 6. 排查

| 现象 | 原因 / 处理 |
|---|---|
| 客户端日志「握手失败：服务端拒绝了本机密钥」 | psk 与服务端 /etc/iptunnel/psk 不一致；在服务端运行 iptunnel-server --client-config 重新生成客户端 ini，或 cat /etc/iptunnel/psk 对比（注意不要带空格换行）。若 7000 上还跑着旧进程，先 systemctl stop iptunnel-server 并 kill 掉残留进程再启动 |
| 客户端一直重连、服务端无「隧道连接」日志 | 安全组没放行 TCP 7000，或 server/port 填错；先在服务器上 ss -ltnp 查看 7000 是否监听 |
| 能连上但访问超时 | Windows 上服务没启动；在本机先 telnet 127.0.0.1 3389 验证 |
| 访问时好时坏、偶发排队 | pool 太小，调大；QUEUE_TIMEOUT 可适当加大 |
| 网站 502 / 连接被重置 | 目标端口在 Windows 上未监听，或程序被防火墙拦截 |
| 服务端启动报 iptables 失败 | 确认 root 运行、iptables 已安装；用 journalctl -u iptunnel-server -n 50 看细节 |
| 修改 PORTS 后不生效 | 改完要 systemctl restart iptunnel-server；全端口模式改 KEEP_PORTS 同理 |
| 客户端提示「初始化虚拟网卡失败」 | 没有以管理员运行，或 wintun.dll 不在 exe 同目录；提示「已存在名为 IP 的虚拟网卡」时先在设备管理器卸载旧网卡 |
| L3 连上了但应用仍显示 127.0.0.1 | 服务端没设 MODE=l3，或客户端 ini 里 mode 仍是 l4；两端必须一致，服务端会拒绝并打印原因 |
| L3 能连、访问超时 | 服务端 iptables 规则没生效：iptables -t nat -L IPTUNNEL_L3 -n -v；确认 ip_forward=1、FORWARD 规则存在 |
| L3 下远程桌面一连就断 | 检查客户端是否为访客加了 /32 路由（route print 10.10.0.0），以及 Windows 防火墙是否把 IP 网卡识别为公用网络（程序会自动设为专用） |
| L3 隧道频繁重连 | 客户端会打印实际 MTU；若不是 1500（Wintun 新建网卡默认 65535），说明 netsh 设置失败，检查是否有安全软件拦截 netsh。记录层已支持单包 64 KiB，但 MTU 正确才能避免分片与丢包 |
| L3 连上后首包有、后续不动 / 只有一瞬间有反应 | 旧版单条记录上限 16 KiB，大包写入失败会让一个方向静默退出，隧道变成单向假死。新版已改为 64 KiB、任一方向写失败即整条重连，并加 15 秒心跳 + 60 秒超时 |
| 客户端提示「添加回程路由失败」 | 访客回包不会走隧道。确认以管理员运行；也可手动执行 netsh interface ipv4 add route prefix=<访客IP>/32 interface=IP nexthop=10.10.0.1 store=active 验证语法 |
| L3 下 DNAT 计数在涨、客户端却一个下行包都收不到 | 报文被 FORWARD 丢掉了。主机若启用 ufw，其链会插在 FORWARD 最前面，而 `-P FORWARD DROP` 会把 DNAT 后的包吃掉。处理：`iptables -I FORWARD 1 -i iptun0 -j ACCEPT`、`iptables -I FORWARD 1 -o iptun0 -j ACCEPT`；新版服务端启动时会强制把这两条置顶，并在 ufw 启用时自动加 `ufw route allow in/out on iptun0`。用 `iptables -S FORWARD | head -4` 确认两条 ACCEPT 在最前面 |
| 运行久了客户端变卡、路由表越来越大 | 全端口 DNAT 会把公网扫描流量也转给 Windows，每个来源都会加一条 /32 回程路由。新版客户端把动态路由限制为 1024 条并按 LRU 淘汰（活跃访问者不会被挤掉），退出时也不再逐条删除（网卡关闭时系统自动清理） |

服务端详细日志（前台）：

~~~bash
sudo iptunnel-server --config /etc/iptunnel/server.conf -v
~~~

---

## 7. 从旧版（TAP/UDP）升级

旧版基于 TAP 虚拟网卡 + UDP + DNAT，长连接（远程桌面）不稳定。新版完全换了传输方式：

1. 重新运行 setup-server.sh：检测到旧配置会自动备份，并清理旧 IPTUNNEL 链与 tap0
2. Windows 端删除旧客户端和 TAP 网卡（设备管理器 -> 网络适配器 -> 卸载 TAP-Windows），改用新的 iptunnel-client.exe
3. 新客户端按需选择模式：mode=l4 只需 server/port/psk/target/pool；mode=l3 还需管理员权限与 wintun.dll

回滚：server.conf.v1.bak.* 保留着旧配置，旧二进制仍在时改名即可；彻底清理用 uninstall-server.sh。

---

## 8. 卸载

~~~bash
sudo bash uninstall-server.sh                  # 全清：服务、iptables、配置、防火墙
sudo bash uninstall-server.sh --keep-config    # 保留 /etc/iptunnel（配置与密钥）
sudo bash uninstall-server.sh --keep-firewall  # 保留防火墙放行
~~~

脚本会删除 IPTUNNEL_TCP / IPTUNNEL_L3 / IPTUNNEL 链、iptun0 / tap0 网卡、L3 的 DNAT/MASQUERADE/FORWARD/MSS 规则、systemd 单元和二进制。阿里云安全组规则不会自动删除，需要到控制台手动移除。

---

## 9. 安全说明

- 隧道内容 AES-256-GCM 加密并校验完整性，公网嗅探只能看到 TCP 流
- 握手使用 PSK + HMAC-SHA256 双向校验，PSK 错误直接断开，不会进入转发
- 每条记录带序号与 AAD，篡改或重放会被拒绝
- PSK 泄露等于把 Windows 上所有被转发端口交给对方，务必保管好 /etc/iptunnel/psk（权限 600），不要提交到代码仓库
- 建议只开放真正需要的端口；KEEP_PORTS 一定要保留 SSH，避免自锁
