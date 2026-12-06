#requires -version 5.1
<#
.SYNOPSIS
    使用 PyInstaller 把 WPS WebDAV 后端打包成单文件 exe。

.DESCRIPTION
    检查并复用项目自带的虚拟环境，安装构建依赖（PyInstaller），
    调用 wps-mount.spec 生成单文件 dist\WpsMount.exe，
    并把配置模板等辅助文件复制到 dist 目录，方便直接分发。

.PARAMETER Configuration
    打包配置，仅允许 Release（占位，保持与常规构建习惯一致）。

.PARAMETER Clean
    打包前清理 build/ 与 dist/ 旧产物。

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Clean
#>
[CmdletBinding()]
param(
    [ValidateSet('Release')]
    [string]$Configuration = 'Release',

    [switch]$Clean
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ProjectRoot = $PSScriptRoot
$VenvPython  = Join-Path -Path $ProjectRoot -ChildPath '.venv\Scripts\python.exe'
$SpecFile    = Join-Path -Path $ProjectRoot -ChildPath 'wps-mount.spec'
$DistDir     = Join-Path -Path $ProjectRoot -ChildPath 'dist'
$BuildDir    = Join-Path -Path $ProjectRoot -ChildPath 'build'

Push-Location -Path $ProjectRoot
try {
    if (-not (Test-Path -LiteralPath $VenvPython)) {
        throw "未找到虚拟环境（$VenvPython）。请先运行：.\setup.ps1"
    }
    if (-not (Test-Path -LiteralPath $SpecFile)) {
        throw "未找到打包配置：$SpecFile"
    }

    if ($Clean.IsPresent) {
        Write-Host '[1/4] 清理旧产物 ...' -ForegroundColor Cyan
        foreach ($dir in @($DistDir, $BuildDir)) {
            if (Test-Path -LiteralPath $dir) {
                Remove-Item -LiteralPath $dir -Recurse -Force
            }
        }
    }

    Write-Host '[2/4] 安装构建依赖（PyInstaller）...' -ForegroundColor Cyan
    & $VenvPython -m pip install --upgrade --disable-pip-version-check -r (Join-Path $ProjectRoot 'requirements-build.txt')
    if ($LASTEXITCODE -ne 0) { throw '安装构建依赖失败。' }

    Write-Host '[3/4] 使用 PyInstaller 打包单文件 exe ...' -ForegroundColor Cyan
    & $VenvPython -m PyInstaller --noconfirm --clean --distpath $DistDir --workpath $BuildDir $SpecFile
    if ($LASTEXITCODE -ne 0) { throw 'PyInstaller 打包失败。' }

    Write-Host '[4/4] 复制辅助文件到 dist ...' -ForegroundColor Cyan
    $exePath = Join-Path -Path $DistDir -ChildPath 'WpsMount.exe'
    if (-not (Test-Path -LiteralPath $exePath)) {
        throw "打包结束但未找到 $exePath"
    }
    foreach ($name in @('config.example.toml', 'README.md')) {
        $src = Join-Path -Path $ProjectRoot -ChildPath $name
        if (Test-Path -LiteralPath $src) {
            Copy-Item -LiteralPath $src -Destination $DistDir -Force
        }
    }

    Write-Host ''
    Write-Host '打包完成！' -ForegroundColor Green
    Write-Host ("可执行文件： {0}" -f $exePath) -ForegroundColor Green
    Write-Host '首次运行会在 exe 同目录自动生成 config.toml；填写 Cookie 后即可启动。'
}
finally {
    Pop-Location
}
