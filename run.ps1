# 启动 WPS WebDAV 服务
#   .\run.ps1          启动服务
#   .\run.ps1 check    仅自检（登录 + 列出文档库）
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$venvPy = Join-Path $root ".venv\Scripts\python.exe"
if (-not (Test-Path $venvPy)) {
    Write-Host "未找到虚拟环境，正在运行 setup.ps1 ..." -ForegroundColor Yellow
    & (Join-Path $root "setup.ps1")
}

$mode = if ($args.Count -gt 0) { $args[0] } else { "" }
switch ($mode) {
    "check" { & $venvPy app.py --check }
    "login" { & $venvPy app.py --login }
    default { & $venvPy app.py }
}
