param(
    [string]$OutExe = '',
    [string]$PicotoolDir = '',
    [switch]$SkipPicotoolBundle
)

$ErrorActionPreference = 'Stop'
$WebHostRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $WebHostRoot
if ([string]::IsNullOrWhiteSpace($OutExe)) {
    $OutExe = Join-Path $RepoRoot 'SoftX-FIDO-Studio.exe'
}
if ([string]::IsNullOrWhiteSpace($PicotoolDir)) {
    $PicotoolDir = Join-Path $WebHostRoot 'bin'
}

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path $csc)) {
    $csc = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (!(Test-Path $csc)) {
    throw "未找到 .NET Framework 4.x csc.exe"
}

$srcCs = Join-Path $WebHostRoot 'src\RskWebHost.cs'
$indexHtml = Join-Path $WebHostRoot 'static\index.html'
if (!(Test-Path $srcCs)) { throw "Missing $srcCs" }
if (!(Test-Path $indexHtml)) { throw "Missing $indexHtml" }

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ('rsk-studio-build-' + [System.Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null

try {
    # Generate a crisp Apple-style 64x64 squircle PNG-backed ICO in memory
    $icoPath = Join-Path $tmpDir 'app.ico'
    $bmp = New-Object System.Drawing.Bitmap 64, 64
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.Clear([System.Drawing.Color]::Transparent)
        $path = New-Object System.Drawing.Drawing2D.GraphicsPath
        $r = 16
        $path.AddArc(2, 2, $r * 2, $r * 2, 180, 90)
        $path.AddArc(62 - $r * 2, 2, $r * 2, $r * 2, 270, 90)
        $path.AddArc(62 - $r * 2, 62 - $r * 2, $r * 2, $r * 2, 0, 90)
        $path.AddArc(2, 62 - $r * 2, $r * 2, $r * 2, 90, 90)
        $path.CloseFigure()
        $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.Point 0, 0),
            (New-Object System.Drawing.Point 64, 64),
            [System.Drawing.Color]::FromArgb(10, 132, 255),
            [System.Drawing.Color]::FromArgb(0, 81, 179)
        )
        $g.FillPath($brush, $path)
        $brush.Dispose()
        $path.Dispose()

        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 4.2
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $g.DrawEllipse($pen, 21, 15, 22, 22)
        $g.DrawLine($pen, 32, 37, 32, 50)
        $g.DrawLine($pen, 32, 44, 40, 44)
        $pen.Dispose()
    } finally {
        $g.Dispose()
    }
    $pngStream = New-Object System.IO.MemoryStream
    $bmp.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $pngBytes = $pngStream.ToArray()
    $pngStream.Dispose()

    $fs = [System.IO.File]::Open($icoPath, [System.IO.FileMode]::Create)
    $bw = New-Object System.IO.BinaryWriter($fs)
    try {
        $bw.Write([uint16]0)
        $bw.Write([uint16]1)
        $bw.Write([uint16]1)
        $bw.Write([byte]64)
        $bw.Write([byte]64)
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([uint16]1)
        $bw.Write([uint16]32)
        $bw.Write([uint32]$pngBytes.Length)
        $bw.Write([uint32]22)
        $bw.Write($pngBytes)
    } finally {
        $bw.Dispose()
        $fs.Dispose()
    }

    $resources = @("/resource:$indexHtml,RSK.index.html")
    $picoExe = Join-Path $PicotoolDir 'picotool.exe'
    if (!$SkipPicotoolBundle -and (Test-Path $picoExe)) {
        $stageDir = Join-Path $tmpDir 'pico-stage'
        New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
        $bundleFiles = @(
            'picotool.exe',
            'enc_bootloader.elf',
            'enc_bootloader_mbedtls.elf',
            'xip_ram_perms.elf',
            'rp2350_otp_contents.json'
        )
        foreach ($fn in $bundleFiles) {
            $fp = Join-Path $PicotoolDir $fn
            if (Test-Path $fp) {
                Copy-Item -Force $fp (Join-Path $stageDir $fn)
            }
        }
        $bundleZip = Join-Path $tmpDir 'picotool-bundle.zip'
        [System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $bundleZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
        $resources += "/resource:$bundleZip,RSK.picotool.zip"
        Write-Host ("Embedded picotool bundle: {0:N2} MB" -f ((Get-Item $bundleZip).Length / 1MB)) -ForegroundColor Cyan
    } else {
        Write-Warning "picotool.exe not found at $picoExe; building UI-only single EXE without embedded picotool bundle."
    }

    $outParent = Split-Path -Parent $OutExe
    if ($outParent) { New-Item -ItemType Directory -Force -Path $outParent | Out-Null }

    $refs = 'System.Web.Extensions.dll,System.Windows.Forms.dll,System.Drawing.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll'
    $cscArgs = @(
        '/nologo',
        '/target:winexe',
        '/optimize+',
        "/win32icon:$icoPath",
        "/out:$OutExe",
        "/reference:$refs"
    ) + $resources + @($srcCs)

    Write-Host "Building standalone GUI executable -> $OutExe" -ForegroundColor Cyan
    & $csc @cscArgs
    if ($LASTEXITCODE -ne 0) {
        throw "csc.exe failed with exit code $LASTEXITCODE"
    }
    Write-Host ("Done: {0} ({1:N2} MB)" -f $OutExe, ((Get-Item $OutExe).Length / 1MB)) -ForegroundColor Green
} finally {
    Remove-Item -Recurse -Force $tmpDir -ErrorAction SilentlyContinue
}
