#requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $Root

$ImageTag = "softx-rskey-offline-builder:v1"
$TarPath = Join-Path $Root "rs-key-offline-builder-v1.tar"
$GzPath = Join-Path $Root "rs-key-offline-builder-v1.tar.gz"

New-Item -ItemType Directory -Force -Path (Join-Path $Root "keys") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $Root "output") | Out-Null

$hasImage = docker images -q $ImageTag
if ([string]::IsNullOrWhiteSpace($hasImage)) {
    if (-not (Test-Path $GzPath) -and -not (Test-Path $TarPath)) {
        $parts = Get-ChildItem -Path $Root -Filter "rs-key-offline-builder-v1.tar.gz.part_*" | Sort-Object Name
        if ($parts.Count -gt 0) {
            Write-Host "Reassembling split archive parts into $GzPath ..." -ForegroundColor Cyan
            $outStream = [System.IO.File]::OpenWrite($GzPath)
            try {
                foreach ($part in $parts) {
                    $inStream = [System.IO.File]::OpenRead($part.FullName)
                    try {
                        $inStream.CopyTo($outStream)
                    } finally {
                        $inStream.Dispose()
                    }
                }
            } finally {
                $outStream.Dispose()
            }
        }
    }

    if (Test-Path $GzPath) {
        Write-Host "Loading offline image from $GzPath ..." -ForegroundColor Cyan
        docker load -i $GzPath
    } elseif (Test-Path $TarPath) {
        Write-Host "Loading offline image from $TarPath ..." -ForegroundColor Cyan
        docker load -i $TarPath
    } else {
        throw "Image $ImageTag not found locally and no archive ($GzPath / $TarPath) exists."
    }
}

Write-Host "Starting SoftX-FIDO / RS-Key Offline Builder Web Console..." -ForegroundColor Cyan
docker compose up -d --no-build

Start-Sleep -Seconds 2
$Url = "http://127.0.0.1:8765"
Write-Host "Offline Builder is running at $Url" -ForegroundColor Green
Start-Process $Url
