
---

## 3. Windows 客户端

### 3.1 部署

1. 把 iptunnel-client.exe 放到任意目录，例如 C:/iptunnel/
2. 在同目录新建 iptunnel-client.ini，内容用安装脚本打印的那一段
3. 双击 iptunnel-client.exe，看到下面的输出即连接成功：

~~~text
iptunnel 客户端
  服务端    1.2.3.4:7000
  转发目标  127.0.0.1:<原端口>
  连接池    16
  配置文件  C:/iptunnel/iptunnel-client.ini
~~~

没有 ini 时直接双击，程序会在同目录生成模板并提示填写，填好再运行即可。

### 3.2 配置项

| 键 | 默认 | 说明 |
|---|---|---|
| server | 必填 | 服务器公网 IP 或域名 |
| port | 7000 | 隧道端口，与服务端 PORT 一致 |
| psk | 必填 | 与服务端 /etc/iptunnel/psk 完全相同的 64 位十六进制 |
| target | 127.0.0.1 | 被访问服务的地址。服务在本机就保持默认 |
| pool | 16 | 常驻空闲隧道数 = 最大同时连接数（1~128） |
| verbose | false | 是否打印每次连接/断开的详细日志 |

pool 就是并发上限：开 1 个远程桌面只用 1 条；一个网页通常同时占 6 条左右。远程桌面 + 网站 + 其他服务共用，建议 16~32；多人使用或高并发网站调到 64。

### 3.3 开机自启

推荐用「任务计划程序」：

~~~powershell
schtasks /Create /TN "iptunnel-client" /TR "C:/iptunnel/iptunnel-client.exe" /SC ONLOGON /RL LIMITED /F
~~~

或把 iptunnel-client.exe 的快捷方式放进启动文件夹（Win+R 输入 shell:startup 打开）。

> 客户端不需要管理员权限，也不会安装驱动或改系统网络设置。

### 3.4 后台运行

关掉黑窗口进程就退出了。想隐藏窗口可用任务计划程序，或用：

~~~bat
start "" /min C:/iptunnel/iptunnel-client.exe
~~~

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
3. 服务器看到的访问者源 IP 是 127.0.0.1（服务端本机），Windows 服务日志里不会是真实公网 IP。需要真实 IP 的话要在应用层用 X-Forwarded-For 之类传递。
4. 客户端的 pool 条连接全部由 Windows 主动外连，所以家里没有公网 IP、没有端口映射也能用。
5. 一条隧道同时只承载一个访问连接，隔离性好；单条隧道断开会自动重连，不影响其他连接。

---

## 6. 排查

| 现象 | 原因 / 处理 |
|---|---|
| 客户端日志「握手失败（psk 不匹配？）」 | psk 与服务端 /etc/iptunnel/psk 不一致，重新复制；注意不要带空格换行 |
| 客户端一直重连、服务端无「隧道连接」日志 | 安全组没放行 TCP 7000，或 server/port 填错；先在服务器上 ss -ltnp 查看 7000 是否监听 |
| 能连上但访问超时 | Windows 上服务没启动；在本机先 telnet 127.0.0.1 3389 验证 |
| 访问时好时坏、偶发排队 | pool 太小，调大；QUEUE_TIMEOUT 可适当加大 |
| 网站 502 / 连接被重置 | 目标端口在 Windows 上未监听，或程序被防火墙拦截 |
| 服务端启动报 iptables 失败 | 确认 root 运行、iptables 已安装；用 journalctl -u iptunnel-server -n 50 看细节 |
| 修改 PORTS 后不生效 | 改完要 systemctl restart iptunnel-server；全端口模式改 KEEP_PORTS 同理 |

服务端详细日志（前台）：

~~~bash
sudo iptunnel-server --config /etc/iptunnel/server.conf -v
~~~

---

## 7. 从旧版（TAP/UDP）升级

旧版基于 TAP 虚拟网卡 + UDP + DNAT，长连接（远程桌面）不稳定。新版完全换了传输方式：

1. 重新运行 setup-server.sh：检测到旧配置会自动备份，并清理旧 IPTUNNEL 链与 tap0
2. Windows 端删除旧客户端和 TAP 网卡（设备管理器 -> 网络适配器 -> 卸载 TAP-Windows），改用新的 iptunnel-client.exe
3. 新客户端只需要 server/port/psk/target/pool 五项，不再需要管理员权限

回滚：server.conf.v1.bak.* 保留着旧配置，旧二进制仍在时改名即可；彻底清理用 uninstall-server.sh。

---

## 8. 卸载

~~~bash
sudo bash uninstall-server.sh                  # 全清：服务、iptables、配置、防火墙
sudo bash uninstall-server.sh --keep-config    # 保留 /etc/iptunnel（配置与密钥）
sudo bash uninstall-server.sh --keep-firewall  # 保留防火墙放行
~~~

脚本会删除 IPTUNNEL_TCP / IPTUNNEL 链、tap0、systemd 单元和二进制。阿里云安全组规则不会自动删除，需要到控制台手动移除。

---

## 9. 安全说明

- 隧道内容 AES-256-GCM 加密并校验完整性，公网嗅探只能看到 TCP 流
- 握手使用 PSK + HMAC-SHA256 双向校验，PSK 错误直接断开，不会进入转发
- 每条记录带序号与 AAD，篡改或重放会被拒绝
- PSK 泄露等于把 Windows 上所有被转发端口交给对方，务必保管好 /etc/iptunnel/psk（权限 600），不要提交到代码仓库
- 建议只开放真正需要的端口；KEEP_PORTS 一定要保留 SSH，避免自锁
