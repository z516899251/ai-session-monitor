#!/usr/bin/env bash
# AI 会话哨兵 — Linux 云服务器一键部署脚本（systemd 常驻，零 npm 依赖）
# 用法：
#   sudo RELAY_TOKEN="这里填你的自定义密钥" RELAY_PORT=18767 bash deploy-linux.sh

set -euo pipefail

INSTALL_DIR="/opt/ai-session-relay"
PORT="${RELAY_PORT:-18767}"
TOKEN="${RELAY_TOKEN:-}"

if [ -z "$TOKEN" ]; then
  TOKEN=$(head -c 24 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 16)
  echo "未指定 RELAY_TOKEN，已自动生成随机强密钥：$TOKEN"
fi

if ! command -v node >/dev/null 2>&1; then
  echo "错误：未检测到 node，请先安装 Node.js 18+（例如 apt install -y nodejs 或 nvm）"
  exit 1
fi

mkdir -p "$INSTALL_DIR"
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
cp "$SCRIPT_DIR/relay.mjs" "$INSTALL_DIR/relay.mjs"

NODE_BIN="$(command -v node)"

cat >/etc/systemd/system/ai-session-relay.service <<EOF
[Unit]
Description=AI Session Monitor Ultra-Low-Traffic Cloud Relay
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
WorkingDirectory=$INSTALL_DIR
Environment=RELAY_HOST=0.0.0.0
Environment=RELAY_PORT=$PORT
Environment=RELAY_TOKEN=$TOKEN
ExecStart=$NODE_BIN $INSTALL_DIR/relay.mjs
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now ai-session-relay.service

echo "============================================================"
echo " 云中继已启动并设为开机自启！"
echo " 监听端口 : $PORT (请在云服务器安全组放行 TCP $PORT)"
echo " 中继密钥 : $TOKEN"
echo " 查看日志 : journalctl -u ai-session-relay -f"
echo "============================================================"
