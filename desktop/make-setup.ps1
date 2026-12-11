# 生成绿色版 zip（解压即用）：desktop\release\WpsMount-v<版本>-win-x64.zip
# 传统向导安装包用 build-installer.ps1（Inno Setup）
$ErrorActionPreference = 'Stop'

$Desktop = $PSScriptRoot
$srcDir = Join-Path $Desktop 'dist-net'
if (-not (Test-Path (Join-Path $srcDir 'WpsMount.exe'))) { throw 'dist-net 不存在，请先运行 build.ps1' }

# 从 csproj 读版本号
[xml]$csproj = Get-Content (Join-Path $Desktop 'Wui\WpsMount.Wui.csproj')
$version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version

$outDir = Join-Path $Desktop 'release'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$zip = Join-Path $outDir ("WpsMount-v{0}-win-x64.zip" -f $version)
if (Test-Path $zip) { Remove-Item $zip -Force }

# 排除运行时生成物，打纯程序包
$pkg = Join-Path $env:TEMP ("wpsmount-pkg-{0}" -f $PID)
if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
New-Item -ItemType Directory -Force -Path $pkg | Out-Null
Copy-Item "$srcDir\*" $pkg -Recurse -Force -Exclude @('config.toml', 'log.txt', 'winfsp-debug.log', 'selftest-result.txt', 'mount-result.txt', 'wui-crash.log')
Compress-Archive -Path "$pkg\*" -DestinationPath $zip -CompressionLevel Optimal
Remove-Item $pkg -Recurse -Force

Write-Host ("OK zip: {0} ({1} MB, {2} 个文件)" -f $zip, [math]::Round((Get-Item $zip).Length / 1MB, 1), (Get-ChildItem $pkg -Recurse -File -ErrorAction SilentlyContinue).Count)
