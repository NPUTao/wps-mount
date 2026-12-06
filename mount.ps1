# 用 Windows 自带「WebClient」把本地 WebDAV 服务映射成盘符（零第三方软件方案）
# 需【以管理员身份】运行本脚本。
#
# 用法示例：
#   .\mount.ps1 -Drive Z -Port 8705 -User wps -Password 你的密码
param(
    [string]$Drive = "Z",
    [int]$Port = 8705,
    [string]$User = "wps",
    [string]$Password = "",
    [string]$HostAddr = "127.0.0.1",
    [string]$DavPath = "/"
)

$ErrorActionPreference = "Stop"

# 检查管理员权限
$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "请以【管理员身份】运行 PowerShell 后再执行本脚本。" -ForegroundColor Red
    exit 1
}

if ([string]::IsNullOrWhiteSpace($Password)) {
    $sec = Read-Host "请输入 config.toml 中 [webdav].password 设置的密码" -AsSecureString
    $Password = [Runtime.InteropServices.Marshal]::PtrToStringAuto(
        [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
}

Write-Host "== 配置 WebClient 允许 HTTP Basic 认证与更大上传体积 ==" -ForegroundColor Cyan
$params = "HKLM:\SYSTEM\CurrentControlSet\Services\WebClient\Parameters"
Set-ItemProperty -Path $params -Name BasicAuthLevel -Value 2 -Type DWord
# 允许约 4GB 的单文件上传（默认仅 50MB）
Set-ItemProperty -Path $params -Name FileSizeLimitInBytes -Value 4294967295 -Type DWord
Restart-Service WebClient -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

$url = "http://${HostAddr}:${Port}${DavPath}"
Write-Host "== 映射 $Drive`: -> $url ==" -ForegroundColor Cyan
cmd /c "net use $Drive`: /delete /y" 2>$null | Out-Null
cmd /c "net use $Drive`: $url /user:$User $Password /persistent:no"
if ($LASTEXITCODE -eq 0) {
    Write-Host "映射成功，打开『此电脑』即可看到 $Drive`: 盘。" -ForegroundColor Green
} else {
    Write-Host "映射失败。请确认服务已启动、账号密码正确；仍失败可用 RaiDrive 挂载。" -ForegroundColor Red
}
