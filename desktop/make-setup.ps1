# 生成 IExpress 安装包：WpsMount-Setup.exe（含 WinFsp 检测 + 桌面快捷方式）
$ErrorActionPreference = "Stop"
$srcDir = "G:\AgentProjects\codearts\wps-mount\desktop\dist-net"
$outExe = "G:\AgentProjects\codearts\wps-mount\desktop\WpsMount-Setup.exe"
$workDir = "$env:TEMP\wpsmount-setup"
if (Test-Path $workDir) { Remove-Item $workDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $workDir | Out-Null

# 1) Install.bat（GBK 编码，中文菜单）
$bat = @'
@echo off
chcp 936 >nul
title WPS 网盘挂载 安装程序
echo.
echo ============================================
echo    WPS 网盘挂载  安装程序
echo ============================================
echo.
set "DEST=%ProgramFiles%\WpsMount"
echo 将安装到: %DEST%
echo.
echo [1/3] 复制程序文件...
mkdir "%DEST%" 2>nul
xcopy /Y /Q "%~dp0*.*" "%DEST%\" >nul
if errorlevel 1 (
  echo 复制失败！请右键安装程序选择"以管理员身份运行"后重试。
  pause
  exit /b 1
)
echo [2/3] 检测 WinFsp 驱动...
reg query "HKLM\SOFTWARE\WOW6432Node\WinFsp" >nul 2>&1
if %errorlevel%==0 goto winfsp_ok
reg query "HKLM\SOFTWARE\WinFsp" >nul 2>&1
if %errorlevel%==0 goto winfsp_ok
echo.
echo   未检测到 WinFsp 驱动（本地磁盘挂载模式需要它）。
echo   不安装也能用：程序会自动退回"网络盘"模式。
set /p DL=  现在打开 WinFsp 官网下载吗？(Y/N):
if /i "%DL%"=="Y" start https://winfsp.dev/rel/
:winfsp_ok
echo [3/3] 创建快捷方式...
choice /C YN /N /M "  创建桌面快捷方式吗？(Y/N):"
if errorlevel 2 goto nodesk
powershell -NoProfile -Command "$w = New-Object -ComObject WScript.Shell; $s = $w.CreateShortcut([Environment]::GetFolderPath('Desktop') + '\WPS 网盘挂载.lnk'); $s.TargetPath = '%DEST%\WpsMount.exe'; $s.WorkingDirectory = '%DEST%'; $s.Save()"
echo   已创建桌面快捷方式。
:nodesk
echo.
echo ============================================
echo    安装完成！运行 WpsMount.exe 即可开始使用。
echo ============================================
pause
'@
[System.IO.File]::WriteAllText("$workDir\install.bat", $bat, [System.Text.Encoding]::GetEncoding(936))

# 2) 复制 dist-net 全部文件（排除运行时生成物），分两个目录打包（SED 单目录最多 26 引用）
Copy-Item "$srcDir\*" $workDir -Recurse -Force -Exclude @("config.toml", "log.txt", "winfsp-debug.log", "selftest-result.txt", "mount-result.txt")
$more = "$workDir\more"
New-Item -ItemType Directory -Force -Path $more | Out-Null
$files = @(Get-ChildItem $workDir -File | Sort-Object Name)
$letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ"
$extra = @()
for ($i = 26; $i -lt $files.Count; $i++) {
    Move-Item $files[$i].FullName $more -Force
    $extra += $files[$i].Name
}
$files = @(Get-ChildItem $workDir -File | Sort-Object Name)
Write-Host "主目录 $($files.Count) 个 + more 目录 $($extra.Count) 个"

# 3) 生成 SED
function Make-SrcSection([string]$dir, [string[]]$names, [string]$idx) {
    $letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ"
    $s = "[SourceFiles$idx]`r`n"
    for ($j = 0; $j -lt $names.Count; $j++) { $s += "%%" + $letters[$j] + "=" + $names[$j] + "`r`n" }
    return $s
}
$sed = "[Version]`r`nClass=IEXPRESS`r`nSEDVersion=3`r`n[Options]`r`n" +
    "PackagePurpose=InstallApp`r`n" +
    "ShowInstallProgram=NO`r`n" +
    "FinishMessage=YES`r`n" +
    "TargetName=$outExe`r`n" +
    "FriendlyName=WPS Mount Installer`r`n" +
    "AppLaunched=install.bat`r`n" +
    "PostInstallCmd=<None>`r`n" +
    "AdminQuietInstCmd=`r`n" +
    "UserQuietInstCmd=`r`n" +
    "[SourceFiles]`r`n" +
    "SourceFiles0=$workDir\`r`n" +
    (Make-SrcSection $workDir ($files | ForEach-Object { $_.Name }) "0")
if ($extra.Count -gt 0) {
    $sed += "SourceFiles1=$more\`r`n" +
        (Make-SrcSection $more $extra "1")
}
[System.IO.File]::WriteAllText("$workDir\setup.sed", $sed, [System.Text.Encoding]::GetEncoding(936))

# 4) IExpress 编译
& "$env:SystemRoot\System32\iexpress.exe" /N "$workDir\setup.sed" | Out-Null
if (Test-Path $outExe) {
    Write-Host "OK 安装包生成: $outExe ($([math]::Round((Get-Item $outExe).Length/1MB,1)) MB)"
} else {
    Write-Host "FAIL 生成失败（检查 SED 内容）:"
    Get-Content "$workDir\setup.sed" | Select-Object -First 12
}
