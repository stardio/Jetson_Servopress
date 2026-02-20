param(
    [string]$JetsonHost = "192.168.49.5",
    [string]$JetsonUser = "jetson",
    [string]$ServiceName = "ls-ethercat-backend"
)

$ErrorActionPreference = "Stop"

Write-Host "[1/3] TCP 22 확인" -ForegroundColor Cyan
Test-NetConnection $JetsonHost -Port 22 | Select-Object ComputerName,RemotePort,TcpTestSucceeded | Format-List

Write-Host "[2/3] systemd 상태 확인" -ForegroundColor Cyan
ssh "$JetsonUser@$JetsonHost" "systemctl --no-pager --full status $ServiceName | head -n 30"

Write-Host "[3/3] API 확인" -ForegroundColor Cyan
$resp = Invoke-RestMethod -Method Get -Uri "http://$JetsonHost:5000/api/health" -TimeoutSec 5
$resp | ConvertTo-Json -Depth 5
