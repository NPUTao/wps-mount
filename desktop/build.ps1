# 构建脚本：用微软官方推荐的 dotnet publish 语法发布到 dist-net
# 注意：不能用单文件发布 —— WinFsp 绑定 winfsp-msil.dll 是 C++/CLI(IJW) 程序集，
#       .NET 单文件部署明确不支持 IJW（微软官方限制），故整目录发布
[CmdletBinding()]
param(
    [ValidateSet('Release')]
    [string]$Configuration = 'Release'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ProjectRoot = $PSScriptRoot
$UserSdk = Join-Path -Path $env:LOCALAPPDATA -ChildPath 'Microsoft\dotnet-sdk\dotnet.exe'
$DotNet = if (Test-Path -LiteralPath $UserSdk) { $UserSdk } else { 'dotnet' }

Write-Host ("使用 SDK： {0}" -f $DotNet) -ForegroundColor Cyan

# 微软官方推荐的 .NET 发布语法（非单文件，支持 WinFsp 的 C++/CLI 绑定）
& $DotNet publish $ProjectRoot `
    -c $Configuration `
    -r win-x64 `
    --self-contained false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o (Join-Path -Path $ProjectRoot -ChildPath 'dist-net')
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败' }

$exe = Join-Path -Path $ProjectRoot -ChildPath 'dist-net\WpsMount.exe'
Write-Host ''
Write-Host '发布完成！' -ForegroundColor Green
Write-Host ("可执行文件： {0}" -f $exe) -ForegroundColor Green
Write-Host '运行  WpsMount.exe selftest  可在 dist-net\selftest-result.txt 查看协议自测结果。'
