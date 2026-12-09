$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$assets = Join-Path $dir "Assets"
$pngPath = Join-Path $assets "tray.png"

# tray.png 已存在（前轮生成）；缺失则用 System.Drawing 重画
if (-not (Test-Path $pngPath)) {
    Add-Type -AssemblyName System.Drawing
    $bmp = New-Object System.Drawing.Bitmap 32,32
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::Transparent)
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255,0,120,212))
    $g.FillRectangle($brush, 1, 1, 30, 30)
    $w = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $g.FillRectangle($w, 8, 11, 16, 9)
    $g.FillEllipse($w, 10, 14, 3, 3)
    $g.FillRectangle($w, 15, 15, 8, 2)
    $g.Dispose()
    $pngMs = New-Object System.IO.MemoryStream
    $bmp.Save($pngMs, [System.Drawing.Imaging.ImageFormat]::Png)
    Set-Content -Path $pngPath -Value $pngMs.ToArray() -Encoding Byte
    $bmp.Dispose()
}

# PNG 包装为 ICO（Vista+ 支持 PNG-in-ICO）：header(6) + entry(16) + png 数据，纯 byte[] 拼接
$png = [IO.File]::ReadAllBytes($pngPath)
$head = [byte[]]@(0,0,1,0,1,0,32,32,0,0,1,0,32,0) +
        [BitConverter]::GetBytes([uint32]$png.Length) +
        [BitConverter]::GetBytes([uint32]22)
[IO.File]::WriteAllBytes((Join-Path $assets "tray.ico"), $head + $png)

$ico = Get-Item (Join-Path $assets "tray.ico")
Write-Host ("tray.png: " + $png.Length + " bytes  tray.ico: " + $ico.Length + " bytes")
