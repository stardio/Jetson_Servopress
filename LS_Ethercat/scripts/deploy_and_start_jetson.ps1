param(
    [string]$JetsonHost = "192.168.49.5",
    [string]$JetsonUser = "jetson",
    [string]$ServiceUser = "root",
    [string]$RemoteDir = "/home/jetson/ls_ethercat_backend",
    [string]$Configuration = "Release",
    [string]$Runtime = "linux-arm64",
    [string]$ServiceName = "ls-ethercat-backend",
    [int]$HealthTimeoutSec = 90
)

$ErrorActionPreference = "Stop"

function Assert-LastExit {
    param([string]$Step)
    if ($LASTEXITCODE -ne 0) {
        throw "$Step failed (exit code $LASTEXITCODE)"
    }
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$deployScript = Join-Path $scriptDir "deploy_jetson.ps1"

if (!(Test-Path $deployScript)) {
    throw "deploy_jetson.ps1 not found: $deployScript"
}

Write-Host "[1/5] Publish + file transfer" -ForegroundColor Cyan
& $deployScript `
    -JetsonHost $JetsonHost `
    -JetsonUser $JetsonUser `
    -RemoteDir $RemoteDir `
    -Configuration $Configuration `
    -Runtime $Runtime
Assert-LastExit "deploy_jetson"

Write-Host "[2/5] Set remote script permissions" -ForegroundColor Cyan
ssh "$JetsonUser@$JetsonHost" "chmod +x $RemoteDir/*.sh"
Assert-LastExit "remote chmod"

Write-Host "[2.5/5] Check remote app artifact" -ForegroundColor Cyan
ssh "$JetsonUser@$JetsonHost" "if [ -x '$RemoteDir/LS_Ethercat' ] || [ -f '$RemoteDir/LS_Ethercat.dll' ]; then ls -l '$RemoteDir/LS_Ethercat' '$RemoteDir/LS_Ethercat.dll' 2>/dev/null || true; else echo 'ERROR: app artifact not found'; exit 127; fi"
Assert-LastExit "remote app artifact check"

Write-Host "[2.6/5] Check remote libsoem" -ForegroundColor Cyan
ssh "$JetsonUser@$JetsonHost" "if ldconfig -p 2>/dev/null | grep -q 'libsoem.so' || [ -f '$RemoteDir/libsoem.so' ] || [ -f '$RemoteDir/soem.so' ]; then echo 'libsoem found'; else echo 'ERROR: libsoem.so not found. Run: sudo $RemoteDir/setup_soem_jetson.sh'; exit 127; fi"
Assert-LastExit "remote libsoem check"

Write-Host "[3/5] Install/restart systemd service" -ForegroundColor Cyan
ssh -tt "$JetsonUser@$JetsonHost" "sudo $RemoteDir/install_systemd_service.sh $RemoteDir $ServiceUser $ServiceName"
Assert-LastExit "systemd install/restart"

Write-Host "[4/5] Check service status" -ForegroundColor Cyan
ssh "$JetsonUser@$JetsonHost" "systemctl --no-pager --full status $ServiceName | head -n 30"
if ($LASTEXITCODE -ne 0) {
    Write-Host "Service status check failed. Recent journal logs:" -ForegroundColor Yellow
    ssh "$JetsonUser@$JetsonHost" "journalctl -u $ServiceName -n 80 --no-pager"
    throw "service status check failed (exit code $LASTEXITCODE)"
}

Write-Host "[5/5] Health Check" -ForegroundColor Cyan
$healthUrl = "http://{0}:5000/api/health" -f $JetsonHost
$ok = $false
$start = Get-Date
while (((Get-Date) - $start).TotalSeconds -lt $HealthTimeoutSec) {
    try {
        $resp = Invoke-RestMethod -Method Get -Uri $healthUrl -TimeoutSec 3
        if ($resp.ok -eq $true) {
            $ok = $true
            Write-Host "Health OK: $($resp.timestamp)" -ForegroundColor Green
            break
        }
    }
    catch {
        Start-Sleep -Milliseconds 700
    }
}

if (-not $ok) {
    Write-Host "Health check failed. Collecting remote diagnostics..." -ForegroundColor Yellow
    ssh "$JetsonUser@$JetsonHost" "systemctl --no-pager --full status $ServiceName | head -n 80"
    ssh "$JetsonUser@$JetsonHost" "journalctl -u $ServiceName -n 120 --no-pager"
    ssh "$JetsonUser@$JetsonHost" "ss -lntp | grep ':5000' || true"
    ssh "$JetsonUser@$JetsonHost" "if command -v curl >/dev/null 2>&1; then curl -fsS http://127.0.0.1:5000/api/health; elif command -v wget >/dev/null 2>&1; then wget -qO- http://127.0.0.1:5000/api/health; else echo 'curl/wget not found'; fi || true"
    throw "Health check failed: $healthUrl"
}

Write-Host "Done: deploy + service start + API check" -ForegroundColor Green
$remoteUiHint = "Remote UI URL: http://localhost:5000/remote ; Backend URL: http://" + $JetsonHost + ":5000"
Write-Host $remoteUiHint -ForegroundColor Yellow
