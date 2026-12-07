# 生成 zip 安装包：WpsMount-v1.0.0-Setup.zip（含 install.bat：WinFsp 检测 + 桌面快捷方式）
$ErrorActionPreference = "Stop"
$srcDir = Join-Path $PSScriptRoot "dist-net"
$batSrc = Join-Path $PSScriptRoot "installer\install.bat"
$zip = Join-Path $PSScriptRoot "WpsMount-v1.0.0-Setup.zip"
$pkg = "$env:TEMP\wpsmount-pkg"
if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
New-Item -ItemType Directory -Force -Path $pkg | Out-Null

# 复制程序文件（排除运行时生成物）
Copy-Item "$srcDir\*" $pkg -Recurse -Force -Exclude @("config.toml", "log.txt", "winfsp-debug.log", "selftest-result.txt", "mount-result.txt")
# 安装脚本
Copy-Item $batSrc "$pkg\install.bat" -Force

if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path "$pkg\*" -DestinationPath $zip -CompressionLevel Optimal
Write-Host "OK zip: $zip ($([math]::Round((Get-Item $zip).Length/1MB,1)) MB, $((Get-ChildItem $pkg -Recurse -File).Count) 个文件)"
