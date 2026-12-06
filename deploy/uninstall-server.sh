#!/usr/bin/env bash
# ============================================================
#  iptunnel 服务端卸载脚本（root 运行）
#
#  用法:
#    sudo bash uninstall-server.sh                  # 全清：服务/规则/配置/防火墙
#    sudo bash uninstall-server.sh --keep-config    # 保留 /etc/iptunnel 配置与密钥
#    sudo bash uninstall-server.sh --keep-firewall  # 保留防火墙放行规则
# ============================================================
set -uo pipefail

[ "$(id -u)" = "0" ] || { echo "请用 root 运行: sudo bash $0"; exit 1; }

KEEP_CONFIG=0
KEEP_FW=0
for a in "$@"; do
    case "$a" in
        --keep-config)   KEEP_CONFIG=1 ;;
        --keep-firewall) KEEP_FW=1 ;;
        -h|--help)
            echo "用法: bash $0 [--keep-config] [--keep-firewall]"
            exit 0 ;;
        *) echo "未知参数: $a"; exit 1 ;;
    esac
done

CONF_DIR=/etc/iptunnel
CONF=$CONF_DIR/server.conf
UNIT=/etc/systemd/system/iptunnel-server.service
BIN=/usr/local/bin/iptunnel-server

# 先记录端口，后面删防火墙规则要用
PORT=""; ALL_PORT="7100"; PORTS=""; UDP_PORTS=""; TUN_NAME=""; CLIENT_IP=""
if [ -f "$CONF" ]; then
    PORT=$(grep -E '^PORT=' "$CONF" | tail -n1 | cut -d= -f2 | tr -d '[:space:]')
    ALL_PORT=$(grep -E '^ALL_PORT=' "$CONF" | tail -n1 | cut -d= -f2 | tr -d ' \r')
    PORTS=$(grep -E '^PORTS=' "$CONF" | tail -n1 | cut -d= -f2 | tr -d ' \r')
    UDP_PORTS=$(grep -E '^UDP_PORTS=' "$CONF" | tail -n1 | cut -d= -f2 | tr -d ' \r')
    TUN_NAME=$(grep -E '^TUN_NAME=' "$CONF" | tail -n1 | cut -d= -f2 | tr -d ' \r')
    CLIENT_IP=$(grep -E '^CLIENT_IP=' "$CONF" | tail -n1 | cut -d= -f2 | tr -d ' \r')
fi
[ -n "$PORT" ] || PORT=7000
[ -n "$ALL_PORT" ] || ALL_PORT=7100
[ -n "$TUN_NAME" ] || TUN_NAME=iptun0
[ -n "$CLIENT_IP" ] || CLIENT_IP=10.10.0.2

echo "[1/4] 停止并移除 systemd 服务"
systemctl stop iptunnel-server 2>/dev/null || true
systemctl disable iptunnel-server 2>/dev/null || true
rm -f "$UNIT"
systemctl daemon-reload 2>/dev/null || true
systemctl reset-failed iptunnel-server 2>/dev/null || true

echo "[2/4] 清理 iptables 规则"
# v2 全端口 REDIRECT 链
for i in $(seq 1 20); do
    iptables -t nat -D PREROUTING -j IPTUNNEL_TCP 2>/dev/null || break
done
iptables -t nat -F IPTUNNEL_TCP 2>/dev/null || true
iptables -t nat -X IPTUNNEL_TCP 2>/dev/null || true

# L3 透明模式：DNAT 链 + 转发/回程/MSS 规则 + TUN 网卡
for i in $(seq 1 20); do
    iptables -t nat -D PREROUTING -j IPTUNNEL_L3 2>/dev/null || break
done
iptables -t nat -F IPTUNNEL_L3 2>/dev/null || true
iptables -t nat -X IPTUNNEL_L3 2>/dev/null || true
for i in $(seq 1 10); do
    iptables -t nat -D POSTROUTING -s 10.10.0.0/24 -j MASQUERADE 2>/dev/null || break
done
for i in $(seq 1 10); do
    iptables -D FORWARD -i "$TUN_NAME" -j ACCEPT 2>/dev/null || break
done
for i in $(seq 1 10); do
    iptables -D FORWARD -o "$TUN_NAME" -j ACCEPT 2>/dev/null || break
done
for i in $(seq 1 10); do
    iptables -t mangle -D FORWARD -o "$TUN_NAME" -p tcp --tcp-flags SYN,RST SYN -j TCPMSS --clamp-mss-to-pmtu 2>/dev/null || break
done
ip link del "$TUN_NAME" 2>/dev/null || true

# v1 遗留（DNAT + TAP + mangle）
for i in $(seq 1 20); do
    iptables -t nat -D PREROUTING -j IPTUNNEL 2>/dev/null || break
done
iptables -t nat -F IPTUNNEL 2>/dev/null || true
iptables -t nat -X IPTUNNEL 2>/dev/null || true
iptables -t mangle -F IPTUNNEL 2>/dev/null || true
iptables -t mangle -X IPTUNNEL 2>/dev/null || true
ip link del tap0 2>/dev/null || true

echo "[3/4] 清理防火墙放行规则"
if [ "$KEEP_FW" = "0" ]; then
    if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then
        firewall-cmd --permanent --remove-port="$PORT/tcp" >/dev/null 2>&1 || true
        firewall-cmd --permanent --remove-port="$ALL_PORT/tcp" >/dev/null 2>&1 || true
        if [ "$PORTS" != "all" ] && [ -n "$PORTS" ]; then
            for p in $(echo "$PORTS" | tr ',' ' '); do
                firewall-cmd --permanent --remove-port="$p/tcp" >/dev/null 2>&1 || true
            done
        fi
        for p in $(echo "$UDP_PORTS" | tr ',' ' '); do
            [ -n "$p" ] && firewall-cmd --permanent --remove-port="$p/udp" >/dev/null 2>&1 || true
        done
        firewall-cmd --reload >/dev/null 2>&1 || true
        echo "  firewalld 规则已移除"
    elif command -v ufw >/dev/null 2>&1; then
        ufw delete allow "$PORT/tcp" >/dev/null 2>&1 || true
        ufw delete allow "$ALL_PORT/tcp" >/dev/null 2>&1 || true
        echo "  ufw 规则已移除"
    fi
else
    echo "  按参数要求保留防火墙规则"
fi

echo "[4/4] 删除程序与配置"
rm -f "$BIN"
if [ "$KEEP_CONFIG" = "0" ]; then
    rm -rf "$CONF_DIR"
    echo "  已删除 $CONF_DIR"
else
    echo "  已保留 $CONF_DIR"
fi

echo
echo "卸载完成。"
echo "阿里云安全组规则不会自动删除，如不再使用请到控制台移除对应端口。"