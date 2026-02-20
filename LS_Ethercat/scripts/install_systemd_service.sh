#!/usr/bin/env bash
set -euo pipefail

# 사용법:
# sudo ./install_systemd_service.sh [APP_DIR] [SERVICE_USER] [SERVICE_NAME]
# 예시:
# sudo ./install_systemd_service.sh /home/ubuntu/ls_ethercat_backend ubuntu ls-ethercat-backend

APP_DIR="${1:-/home/ubuntu/ls_ethercat_backend}"
SERVICE_USER="${2:-ubuntu}"
SERVICE_NAME="${3:-ls-ethercat-backend}"
SERVICE_PATH="/etc/systemd/system/${SERVICE_NAME}.service"

if [[ $EUID -ne 0 ]]; then
  echo "sudo로 실행하세요."
  exit 1
fi

if [[ ! -x "${APP_DIR}/run_backend_jetson.sh" ]]; then
  echo "실행 스크립트를 찾을 수 없거나 실행 권한이 없습니다: ${APP_DIR}/run_backend_jetson.sh"
  echo "먼저 chmod +x ${APP_DIR}/run_backend_jetson.sh 를 실행하세요."
  exit 1
fi

cat > "${SERVICE_PATH}" <<EOF
[Unit]
Description=LS EtherCAT Backend Service
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=${SERVICE_USER}
WorkingDirectory=${APP_DIR}
ExecStart=${APP_DIR}/run_backend_jetson.sh
Restart=always
RestartSec=2

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable "${SERVICE_NAME}"
systemctl restart "${SERVICE_NAME}"

systemctl --no-pager --full status "${SERVICE_NAME}" || true

echo "설치 완료: ${SERVICE_NAME}"
echo "로그 확인: journalctl -u ${SERVICE_NAME} -f"
