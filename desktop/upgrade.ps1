# 一键升级全部组件：NuGet 包 → 编译 → 部署 → 重启
# 用法：powershell -ExecutionPolicy Bypass -File upgrade.ps1 -RunDir "F:\WPS Colde Bridge\dist"
# 编译失败则中止（不杀进程、不部署，当前运行版本不受影响）。
# 注意：不要设 $ErrorActionPreference="Stop"——外部命令(dotnet)写 stderr 时
#       PowerShell 会包装成 ErrorRecord 直接终止脚本（窗口闪退看不到任何输出）。
param([string]$RunDir = "F:\WPS Colde Bridge\dist")

$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$sdk = "$env:LOCALAPPDATA\Microsoft\dotnet-sdk\dotnet.exe"
if (-not (Test-Path $sdk)) { $sdk = "dotnet" }
$proj = Join-Path $desktop "WpsMount.csproj"

try {
    Write-Host "== WpsMount 一键升级 ==" -ForegroundColor Cyan

    Write-Host "[1/4] 升级全部 NuGet 包（最新稳定版）……" -ForegroundColor Cyan
    [xml]$csproj = Get-Content $proj
    $pkgs = @($csproj.Project.ItemGroup.PackageReference | ForEach-Object { $_.Include } | Select-Object -Unique)
    foreach ($p in $pkgs) {
        Write-Host "  -> $p"
        & $sdk add $proj package $p --no-restore | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Host "  !! $p 升级失败，保持原版本" -ForegroundColor Yellow }
    }

    Write-Host "[2/4] 重新编译……" -ForegroundColor Cyan
    & powershell -ExecutionPolicy Bypass -File (Join-Path $desktop "build.ps1")
    if ($LASTEXITCODE -ne 0) {
        Write-Host "编译失败：已中止升级，未部署、未重启，当前版本不受影响。" -ForegroundColor Red
        Read-Host "按回车关闭"
        exit 1
    }

    Write-Host "[3/4] 部署到 $RunDir ……" -ForegroundColor Cyan
    Get-Process WpsMount -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 1
    Copy-Item (Join-Path $desktop "dist-net\*") $RunDir -Recurse -Force `
        -Exclude @("config.toml", "log.txt", "winfsp-debug.log", "selftest-result.txt")

    Write-Host "[4/4] 重启应用……" -ForegroundColor Cyan
    Start-Process (Join-Path $RunDir "WpsMount.exe") -WorkingDirectory $RunDir
    Write-Host "一键升级完成。" -ForegroundColor Green
    Read-Host "按回车关闭"
}
catch {
    Write-Host "升级失败：$_" -ForegroundColor Red
    Read-Host "按回车关闭"
    exit 1
}
