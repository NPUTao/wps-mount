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