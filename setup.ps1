# 一键环境准备：检测/安装 Python 3.11+，创建虚拟环境并安装依赖
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

Write-Host "== 检测 Python ==" -ForegroundColor Cyan
$pyLauncher = $null
if (Get-Command py -ErrorAction SilentlyContinue) {
    $pyLauncher = "py"
} elseif (Get-Command python -ErrorAction SilentlyContinue) {
    $pyLauncher = "python"
}

if (-not $pyLauncher) {
    Write-Host "未检测到 Python，尝试用 winget 安装 Python 3.12 ..." -ForegroundColor Yellow
    if (Get-Command winget -ErrorAction SilentlyContinue) {
        winget install -e --id Python.Python.3.12 --accept-source-agreements --accept-package-agreements
        # 刷新当前会话 PATH（尽力而为）
        $env:Path = [System.Environment]::GetEnvironmentVariable("Path", "Machine") + ";" + [System.Environment]::GetEnvironmentVariable("Path", "User")
        if (Get-Command py -ErrorAction SilentlyContinue) { $pyLauncher = "py" }
        elseif (Get-Command python -ErrorAction SilentlyContinue) { $pyLauncher = "python" }
    }
}

if (-not $pyLauncher) {
    Write-Host "自动安装失败，请手动安装 Python 3.11+：" -ForegroundColor Red
    Write-Host "  https://www.python.org/downloads/  （安装时勾选 Add Python to PATH）" -ForegroundColor Red
    exit 1
}

Write-Host "== 创建虚拟环境 .venv ==" -ForegroundColor Cyan
if ($pyLauncher -eq "py") {
    py -3 -m venv .venv
} else {
    python -m venv .venv
}

$venvPy = Join-Path $root ".venv\Scripts\python.exe"
if (-not (Test-Path $venvPy)) {
    Write-Host "虚拟环境创建失败，请检查 Python 安装。" -ForegroundColor Red
    exit 1
}

Write-Host "== 安装依赖 ==" -ForegroundColor Cyan
& $venvPy -m pip install --upgrade pip
& $venvPy -m pip install -r requirements.txt

Write-Host ""
Write-Host "环境准备完成！" -ForegroundColor Green
Write-Host "下一步：编辑 config.toml 填写 Cookie，然后运行：  .\run.ps1 check"
