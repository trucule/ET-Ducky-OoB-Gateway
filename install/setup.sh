#!/usr/bin/env bash
set -euo pipefail

APP_DIR="/opt/etducky-gateway"
SERVICE_FILE="etducky-gateway.service"

echo "[setup] Creating service account..."
id -u etducky >/dev/null 2>&1 || sudo useradd --system --home "${APP_DIR}" --shell /usr/sbin/nologin etducky

echo "[setup] Creating app directory..."
sudo mkdir -p "${APP_DIR}"
sudo chown -R etducky:etducky "${APP_DIR}"

echo "[setup] Installing systemd unit..."
sudo cp "${SERVICE_FILE}" /etc/systemd/system/etducky-gateway.service
sudo systemctl daemon-reload
sudo systemctl enable etducky-gateway.service

sudo chmod +x "${APP_DIR}/ETDucky.Gateway" 2>/dev/null || true

echo "[setup] Setup complete. Deploy binary and appsettings.json to ${APP_DIR}, then run:"
echo "  sudo systemctl start etducky-gateway.service"
