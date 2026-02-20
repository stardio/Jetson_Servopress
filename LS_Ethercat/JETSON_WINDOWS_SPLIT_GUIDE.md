# Jetson(핵심 제어) + Windows(복잡 UI) 분리 가이드

## 1) 목표 구조
- Jetson Nano Ubuntu: EtherCAT 제어 코어 실행 (`EtherCATService` + REST API)
- Windows PC: 운영 UI/감시 UI 실행, Jetson API 호출

## 2) 백엔드 API 엔드포인트
기본 주소: `http://<jetson-ip>:5000`

- `GET /api/health`
- `GET /api/adapters`
- `POST /api/connect` `{ "adapterName": "eth0" }`
- `POST /api/disconnect`
- `GET /api/status`
- `GET /api/logs`
- `POST /api/axis/{axis}/servo-on`
- `POST /api/axis/{axis}/servo-off`
- `POST /api/axis/{axis}/fault-reset`
- `POST /api/axis/{axis}/homing`
- `POST /api/axis/{axis}/move` `{ "targetPosition": 10000, "velocity": 5000, "relative": false }`
- `POST /api/axis/{axis}/stop`
- `POST /api/axis/{axis}/digital-output` `{ "value": 1 }`
- `POST /api/axis/{axis}/read-status`

`axis`는 0 기반 인덱스입니다. 1축 구성에서는 `axis=0`만 사용하세요.

## 3) 백엔드 전용 모드 실행 (Jetson)
환경변수로 UI를 비활성화하고 API만 띄웁니다.

```bash
export BACKEND_ONLY=true
export ASPNETCORE_URLS=http://0.0.0.0:5000
# 기본값은 1축 모드(axis=0만 허용)입니다.
# 다축 허용이 필요하면 아래를 설정하세요.
# export SINGLE_AXIS_MODE=false
dotnet LS_Ethercat.dll
```

또는 실행 시 한 줄:

```bash
BACKEND_ONLY=true ASPNETCORE_URLS=http://0.0.0.0:5000 dotnet LS_Ethercat.dll
```

## 4) Windows UI 연동 권장 순서
1. `GET /api/health`로 통신 확인
2. `GET /api/adapters`로 Jetson NIC 식별
3. `POST /api/connect`로 EtherCAT 연결
4. `POST /api/axis/0/servo-on`
5. `POST /api/axis/0/move`
6. 주기적으로 `GET /api/status` 폴링

## 5) 1축 서보프레스 권장 운용
- `AxisCount=3` 구조는 유지하되 실제 운용은 `ActiveAxisCount=1`로 제한
- UI는 X축(0번 축)만 노출
- 긴급정지/인터락 로직은 백엔드 API 호출 전단에서 강제

## 6) 주의사항
- 현재 네이티브 연동은 Windows DLL(`soem.dll`, `wpcap.dll`) 기준 코드가 남아있으므로,
  Jetson에서는 `libsoem.so` 기반 로더 분기가 필요합니다.
- 네트워크 어댑터 열거(`NpcapInterop`)는 Linux에서 사용하지 않도록 교체하세요.

## 7) 배포 스크립트 사용법

### 7-1. Jetson에서 SOEM 설치 (1회)

Jetson에서 아래를 실행:

```bash
cd /home/ubuntu
chmod +x setup_soem_jetson.sh
sudo ./setup_soem_jetson.sh
```

스크립트 위치: [scripts/setup_soem_jetson.sh](scripts/setup_soem_jetson.sh)

### 7-2. Windows에서 publish + 전송

Windows PowerShell에서:

```powershell
cd LS_Ethercat\scripts
.\deploy_jetson.ps1 -JetsonHost 192.168.0.50 -JetsonUser ubuntu
```

스크립트 위치: [scripts/deploy_jetson.ps1](scripts/deploy_jetson.ps1)

### 7-2-1. Windows에서 한 번에 배포+기동+헬스체크

Windows PowerShell에서:

```powershell
cd LS_Ethercat\scripts
.\deploy_and_start_jetson.ps1 -JetsonHost 192.168.49.5 -JetsonUser jetson
```

스크립트 위치: [scripts/deploy_and_start_jetson.ps1](scripts/deploy_and_start_jetson.ps1)

### 7-3. Jetson에서 백엔드 실행

Jetson에서:

```bash
cd /home/ubuntu/ls_ethercat_backend
chmod +x run_backend_jetson.sh
./run_backend_jetson.sh
```

스크립트 위치: [scripts/run_backend_jetson.sh](scripts/run_backend_jetson.sh)

### 7-3-1. 부팅 시 자동 실행(systemd)

Jetson에서:

```bash
cd /home/ubuntu/ls_ethercat_backend
chmod +x install_systemd_service.sh run_backend_jetson.sh
sudo ./install_systemd_service.sh /home/ubuntu/ls_ethercat_backend ubuntu ls-ethercat-backend
```

서비스 상태 확인:

```bash
systemctl status ls-ethercat-backend
journalctl -u ls-ethercat-backend -f
```

제거가 필요하면:

```bash
cd /home/ubuntu/ls_ethercat_backend
chmod +x uninstall_systemd_service.sh
sudo ./uninstall_systemd_service.sh ls-ethercat-backend
```

스크립트 위치:
- [scripts/install_systemd_service.sh](scripts/install_systemd_service.sh)
- [scripts/uninstall_systemd_service.sh](scripts/uninstall_systemd_service.sh)
- [scripts/ls-ethercat-backend.service](scripts/ls-ethercat-backend.service)

### 7-4. 실행 확인

Windows 또는 Jetson에서:

```bash
curl http://<jetson-ip>:5000/api/health
```

추가 점검(Windows에서):

```powershell
cd LS_Ethercat\scripts
.\check_jetson_backend.ps1 -JetsonHost 192.168.49.5 -JetsonUser jetson
```

스크립트 위치: [scripts/check_jetson_backend.ps1](scripts/check_jetson_backend.ps1)

