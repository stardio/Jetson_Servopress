param(
    [string]$JetsonHost = "192.168.0.50",
    [string]$JetsonUser = "ubuntu",
    [string]$RemoteDir = "/home/ubuntu/ls_ethercat_backend",
    [string]$Configuration = "Release",
    [string]$Runtime = "linux-arm64"
)

$ErrorActionPreference = "Stop"

function Assert-LastExit {
    param([string]$Step)
    if ($LASTEXITCODE -ne 0) {
        throw "$Step failed (exit code $LASTEXITCODE)"
    }
}

$projectRoot = Split-Path -Parent $PSScriptRoot
$projectFile = Join-Path $projectRoot "LS_Ethercat.csproj"
$publishDir = Join-Path $projectRoot "publish\$Runtime"
$archivePath = Join-Path $projectRoot "publish\$Runtime.tar"

Write-Host "[1/4] dotnet publish 시작..." -ForegroundColor Cyan

dotnet publish $projectFile -c $Configuration -r $Runtime --self-contained true -o $publishDir
Assert-LastExit "dotnet publish"

Write-Host "[2/4] 원격 디렉터리 준비..." -ForegroundColor Cyan
ssh "$JetsonUser@$JetsonHost" "mkdir -p $RemoteDir"
Assert-LastExit "remote directory prepare"

Write-Host "[3/4] publish 산출물 아카이브 생성/전송..." -ForegroundColor Cyan
if (Test-Path $archivePath) {
    Remove-Item -Force $archivePath
}

tar -cf $archivePath -C $publishDir .
Assert-LastExit "create publish archive"

scp "$archivePath" "$JetsonUser@$JetsonHost`:$RemoteDir/app.tar"
Assert-LastExit "publish artifact archive copy"

ssh "$JetsonUser@$JetsonHost" "tar -xf $RemoteDir/app.tar -C $RemoteDir && rm -f $RemoteDir/app.tar"
Assert-LastExit "remote archive extract"

Write-Host "[4/4] 운영 스크립트 전송..." -ForegroundColor Cyan
$scriptFiles = @(
    "run_backend_jetson.sh",
    "setup_soem_jetson.sh",
    "install_systemd_service.sh",
    "uninstall_systemd_service.sh",
    "ls-ethercat-backend.service"
)

foreach ($scriptFile in $scriptFiles) {
    $localPath = Join-Path $PSScriptRoot $scriptFile
    if (!(Test-Path $localPath)) {
        throw "script file not found: $localPath"
    }

    scp "$localPath" "$JetsonUser@$JetsonHost`:$RemoteDir/"
    Assert-LastExit "script copy: $scriptFile"
}

ssh "$JetsonUser@$JetsonHost" "chmod +x $RemoteDir/*.sh"
Assert-LastExit "remote chmod for .sh scripts"

ssh "$JetsonUser@$JetsonHost" "if [ -f '$RemoteDir/LS_Ethercat' ]; then chmod +x '$RemoteDir/LS_Ethercat'; fi"
Assert-LastExit "remote chmod for LS_Ethercat"

if (Test-Path $archivePath) {
    Remove-Item -Force $archivePath
}

Write-Host "배포 완료" -ForegroundColor Green
Write-Host "Jetson 실행 예시:" -ForegroundColor Yellow
Write-Host "ssh $JetsonUser@$JetsonHost 'cd $RemoteDir && ./run_backend_jetson.sh'"
