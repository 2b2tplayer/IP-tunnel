#!/usr/bin/env bash
# ============================================================
#  iptunnel 服务端安装脚本（阿里云 ECS / Alibaba Cloud Linux 3，root 运行）
#
#  架构：Windows 客户端主动连服务器的 TCP 隧道端口，服务器把公网入站
#        TCP 连接（默认所有端口）经隧道转发到 Windows 上监听的服务。
#        不再需要 TAP 虚拟网卡 / 内核转发 / DNAT。
#
#  用法：sudo bash setup-server.sh
#  可重复执行；旧版 TAP 配置会自动备份为 server.conf.v1.bak
# ============================================================
set -euo pipefail

[ "$(id -u)" = "0" ] || { echo "请用 root 运行: sudo bash $0"; exit 1; }

SCRIPT_DIR=$(cd "$(dirname "$0")" && pwd)
CONF_DIR=/etc/iptunnel
CONF=$CONF_DIR/server.conf
PSK_FILE=$CONF_DIR/psk
BIN_DST=/usr/local/bin/iptunnel-server
UNIT=/etc/systemd/system/iptunnel-server.service
DEFAULT_PORT=7000

BIN=""
for c in "$SCRIPT_DIR/iptunnel-server" "$SCRIPT_DIR/../out/linux/iptunnel-server" "$(command -v iptunnel-server || true)"; do
    if [ -n "$c" ] && [ -f "$c" ]; then BIN=$c; break; fi
done
[ -n "$BIN" ] || { echo "未找到 iptunnel-server，请把二进制放到本脚本同目录后重试"; exit 1; }

echo "[1/5] 安装目录与二进制"
install -d -m 700 "$CONF_DIR"
# 覆盖正在运行的可执行文件会报 Text file busy，先停服务
if systemctl list-unit-files 2>/dev/null | grep -q '^iptunnel-server\.service'; then
    systemctl stop iptunnel-server 2>/dev/null || true
fi
install -m 755 "$BIN" "$BIN_DST"

echo "[2/5] 检查配置文件"
if [ -f "$CONF" ] && grep -qE '^(TUN_DEV|UDP_PORT)=' "$CONF"; then
    bak="$CONF.v1.bak.$(date +%Y%m%d%H%M%S)"
    mv "$CONF" "$bak"
    echo "  检测到旧版(TAP/UDP)配置，已备份为 $bak"
fi
# 配置不存在时由二进制在 --setup-only 阶段自动生成

echo "[3/5] 下发环境配置（iptables REDIRECT + 防火墙）"
if ! "$BIN_DST" --setup-only --config "$CONF"; then
    echo "⚠ 环境配置未完全成功，仍继续安装。"
    echo "  服务启动时会再次尝试；排查: journalctl -u iptunnel-server -n 50"
fi

echo "[4/5] 安装 systemd 服务"
cat > "$UNIT" <<'EOF'
[Unit]
Description=iptunnel server (reverse TCP relay)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
ExecStart=/usr/local/bin/iptunnel-server --config /etc/iptunnel/server.conf
Restart=always
RestartSec=3
LimitNOFILE=65535

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable iptunnel-server >/dev/null
systemctl restart iptunnel-server
sleep 1

echo "[5/5] 完成"
systemctl --no-pager --full status iptunnel-server | head -n 5 || true

PORT=$(grep -E '^PORT=' "$CONF" 2>/dev/null | tail -n1 | cut -d= -f2 | tr -d '[:space:]')
[ -n "$PORT" ] || PORT=$DEFAULT_PORT
PSK=$(tr -d '[:space:]' < "$PSK_FILE" 2>/dev/null || true)
MODE=$(grep -E '^MODE=' "$CONF" 2>/dev/null | tail -n1 | cut -d= -f2 | tr -d '[:space:]')
[ -n "$MODE" ] || MODE=l3
TUN_IP=$(grep -E '^TUN_IP=' "$CONF" 2>/dev/null | tail -n1 | cut -d= -f2 | tr -d '[:space:]')
[ -n "$TUN_IP" ] || TUN_IP=10.10.0.1
CLIENT_IP=$(grep -E '^CLIENT_IP=' "$CONF" 2>/dev/null | tail -n1 | cut -d= -f2 | tr -d '[:space:]')
[ -n "$CLIENT_IP" ] || CLIENT_IP=10.10.0.2
TUN_MTU=$(grep -E '^TUN_MTU=' "$CONF" 2>/dev/null | tail -n1 | cut -d= -f2 | tr -d '[:space:]')
[ -n "$TUN_MTU" ] || TUN_MTU=1500

PUBIP=$(curl -s --max-time 4 https://api.ipify.org 2>/dev/null || true)
if [ -z "$PUBIP" ]; then
    PUBIP=$(curl -s --max-time 4 https://ifconfig.me 2>/dev/null || true)
fi
[ -n "$PUBIP" ] || PUBIP="<服务器公网IP>"

cat > "$CONF_DIR/client.ini" <<EOF
server=$PUBIP
port=$PORT
psk=$PSK
mode=$MODE
l3_ip=$CLIENT_IP
l3_gateway=$TUN_IP
l3_mtu=$TUN_MTU
target=127.0.0.1
pool=16
verbose=false
EOF

echo
echo "==================== Windows 客户端配置 ===================="
cat "$CONF_DIR/client.ini"
echo "==========================================================="
echo "把上面的内容保存为 iptunnel-client.exe 同目录的 iptunnel-client.ini"
echo
echo "服务端配置 : $CONF （修改后 systemctl restart iptunnel-server）"
echo "预共享密钥 : $PSK_FILE"
echo
echo "阿里云安全组需要放行："
echo "  - TCP $PORT        （隧道端口，客户端主动外连）"
echo "  - 你要访问的服务端口，例如 TCP 3389（远程桌面）"
echo "    全端口模式只在本机 iptables 做 REDIRECT/DNAT，安全组仍需按需放行。"
echo
echo "本机防火墙已由程序自动放行 TCP $PORT 与转发落地端口。"
echo
if [ "$MODE" = "l3" ]; then
    echo "当前为 L3 透明模式（应用可见真实来源 IP）："
    echo "  1. 把 wintun.dll 与 iptunnel-client.exe 放在同一目录"
    echo "  2. 双击客户端，自动请求管理员权限（UAC）"
    echo "  3. 客户端会创建 iptunnel 虚拟网卡 $CLIENT_IP/24，网关 $TUN_IP"
    echo "  4. 验证: ip -4 addr show iptun0 ; iptables -t nat -L IPTUNNEL_L3 -n -v"
else
    echo "当前为 L4 反向中继模式（应用看到 127.0.0.1；需要真实 IP 请设 MODE=l3）。"
fi