# 安装 .NET 8 SDK（微软官方脚本，用户级目录，无需管理员）
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$sdkDir = Join-Path -Path $env:LOCALAPPDATA -ChildPath 'Microsoft\dotnet-sdk'
New-Item -ItemType Directory -Force -Path $sdkDir | Out-Null
$installer = Join-Path -Path $env:TEMP -ChildPath 'dotnet-install.ps1'
if (-not (Test-Path -LiteralPath $installer)) {
    Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer -UseBasicParsing
}
& powershell -NoProfile -ExecutionPolicy Bypass -File $installer -Channel 8.0 -InstallDir $sdkDir
if ($LASTEXITCODE -ne 0) { throw 'dotnet-install 失败' }
Write-Output "SDK_DIR=$sdkDir"
& (Join-Path -Path $sdkDir -ChildPath 'dotnet.exe') --list-sdks
