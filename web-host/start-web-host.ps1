param(
    [int]$Port = 8765,
    [switch]$NoBrowser,
    [switch]$Rebuild
)

$ErrorActionPreference = 'Stop'
$HostRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$BinDir = Join-Path $HostRoot 'bin'
$ExePath = Join-Path $BinDir 'RskWebHost.exe'
$SrcPath = Join-Path $HostRoot 'src\RskWebHost.cs'
$IndexPath = Join-Path $HostRoot 'static\index.html'

New-Item -ItemType Directory -Force -Path $BinDir | Out-Null

$needBuild = $Rebuild -or !(Test-Path $ExePath)
if (!$needBuild) {
    if ((Get-Item $SrcPath).LastWriteTimeUtc -gt (Get-Item $ExePath).LastWriteTimeUtc) {
        $needBuild = $true
    }
}

if ($needBuild) {
    $csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (!(Test-Path $csc)) {
        $csc = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
    }
    if (!(Test-Path $csc)) {
        throw "未找到 .NET Framework 4.x csc.exe，无法编译 RskWebHost.cs"
    }
    Write-Host "Compiling RskWebHost.exe..." -ForegroundColor Cyan
    $refs = 'System.Web.Extensions.dll,System.Windows.Forms.dll,System.Drawing.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll'
    & $csc /nologo /target:winexe /optimize+ "/out:$ExePath" "/reference:$refs" "/resource:$IndexPath,RSK.index.html" $SrcPath
    if ($LASTEXITCODE -ne 0) {
        throw "csc.exe 编译失败 (exit=$LASTEXITCODE)"
    }
}

$argsList = @('--port', $Port.ToString(), '--root', $HostRoot)
if ($NoBrowser) {
    $argsList += '--no-browser'
}

Start-Process -FilePath $ExePath -ArgumentList $argsList -WorkingDirectory $HostRoot
