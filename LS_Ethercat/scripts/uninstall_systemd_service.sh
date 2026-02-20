#!/usr/bin/env bash
set -euo pipefail

# 사용법:
# sudo ./uninstall_systemd_service.sh [SERVICE_NAME]

SERVICE_NAME="${1:-ls-ethercat-backend}"
SERVICE_PATH="/etc/systemd/system/${SERVICE_NAME}.service"

if [[ $EUID -ne 0 ]]; then
  echo "sudo로 실행하세요."
  exit 1
fi

systemctl stop "${SERVICE_NAME}" || true
systemctl disable "${SERVICE_NAME}" || true
rm -f "${SERVICE_PATH}"
systemctl daemon-reload
systemctl reset-failed || true

echo "제거 완료: ${SERVICE_NAME}"
