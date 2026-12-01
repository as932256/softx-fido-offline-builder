#requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $Root

$ImageTag = "softx-rskey-offline-builder:v1"
$TarPath = Join-Path $Root "rs-key-offline-builder-v1.tar"

Write-Host "[1/3] Checking Docker..." -ForegroundColor Cyan
docker version | Out-Null

Write-Host "[2/3] Building offline builder image ($ImageTag)..." -ForegroundColor Cyan
Write-Host "      This step runs online once to cache Nix toolchain, patched picotool, and Cargo crates."
docker build -t $ImageTag -f Dockerfile .

Write-Host "[3/3] Exporting portable offline image archive -> $TarPath ..." -ForegroundColor Cyan
docker save -o $TarPath $ImageTag

$sizeMB = [Math]::Round((Get-Item $TarPath).Length / 1MB, 1)
Write-Host ""
Write-Host "DONE! Offline image archive created ($sizeMB MB): $TarPath" -ForegroundColor Green
Write-Host "You can now copy the entire folder (or the .tar + docker-compose.yml + keys/ + output/) to an air-gapped machine." -ForegroundColor Yellow
Write-Host "On the offline machine, load with: docker load -i rs-key-offline-builder-v1.tar" -ForegroundColor Yellow
