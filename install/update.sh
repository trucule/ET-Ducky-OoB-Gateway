#!/usr/bin/env bash
set -euo pipefail

APP_DIR="/opt/etducky-gateway"
ARCHIVE_PATH="${1:-}"

if [[ -z "${ARCHIVE_PATH}" ]]; then
  echo "Usage: $0 /path/to/ETDucky.Gateway.tar.gz"
  exit 1
fi

echo "[update] Stopping service..."
sudo systemctl stop etducky-gateway.service

echo "[update] Extracting package to ${APP_DIR}..."
sudo tar -xzf "${ARCHIVE_PATH}" -C "${APP_DIR}"
sudo chmod +x "${APP_DIR}/ETDucky.Gateway"
sudo chown -R etducky:etducky "${APP_DIR}"

echo "[update] Starting service..."
sudo systemctl start etducky-gateway.service

echo "[update] Done."
