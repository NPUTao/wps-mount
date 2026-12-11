# 用 Inno Setup 6 生成传统安装向导：desktop\release\WpsMount-v<版本>-Setup.exe
$ErrorActionPreference = 'Stop'

$Desktop = $PSScriptRoot
$iscc = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw '未找到 Inno Setup 6（winget install JRSoftware.InnoSetup）' }
if (-not (Test-Path (Join-Path $Desktop 'dist-net\WpsMount.exe'))) { throw 'dist-net 不存在，请先运行 build.ps1' }

# 版本号从 csproj 读取
[xml]$csproj = Get-Content (Join-Path $Desktop 'Wui\WpsMount.Wui.csproj')
$version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version

& $iscc (Join-Path $Desktop 'setup.iss') /DAppVersion=$version
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup 打包失败' }

Write-Host ''
Write-Host ("安装包: {0}" -f (Join-Path $Desktop ("release\WpsMount-v{0}-Setup.exe" -f $version))) -ForegroundColor Green
