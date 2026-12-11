# 构建脚本：编译 WinUI 3 前端（Wui）→ 输出完整运行目录到 dist-net
# 注意：必须用 VS MSBuild——dotnet CLI 缺少 AppxPackage PRI 任务（MSB4062）。
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'

$Desktop = $PSScriptRoot
$WuiProj = Join-Path $Desktop 'Wui\WpsMount.Wui.csproj'

# vswhere 定位 MSBuild（VS 2022 或 Build Tools，需含 MSBuild 组件）
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw '未找到 MSBuild（需安装 VS 2022 或 Build Tools）' }
Write-Host ("MSBuild: {0}" -f $msbuild) -ForegroundColor Cyan

& $msbuild $WuiProj /restore /p:Configuration=$Configuration /p:Platform=x64 /v:m /nologo
if ($LASTEXITCODE -ne 0) { throw 'MSBuild 编译失败' }

# 输出目录 → dist-net（upgrade.ps1 / make-setup.ps1 / build-installer 以此为源）
$src = Join-Path $Desktop "Wui\bin\x64\$Configuration\net8.0-windows10.0.19041.0\win-x64"
if (-not (Test-Path (Join-Path $src 'WpsMount.exe'))) { throw "构建产物缺失：$src" }
$dst = Join-Path $Desktop 'dist-net'
if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }
Copy-Item $src $dst -Recurse -Force

Write-Host ''
Write-Host '构建完成！' -ForegroundColor Green
Write-Host ("运行目录   : {0}" -f $dst)
Write-Host ("可执行文件 : {0}" -f (Join-Path $dst 'WpsMount.exe'))
