@echo off
chcp 65001 >nul
setlocal

set "SCRIPT=%~dp0scripts\Toggle-AutoStart.ps1"

net session >nul 2>&1
if errorlevel 1 goto ELEVATE

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%"
set "EXITCODE=%errorlevel%"
exit /b %EXITCODE%

:ELEVATE
echo 正在请求管理员权限以切换 FanDesk 开机自启...
set "FANDESK_AUTOSTART_SCRIPT=%SCRIPT%"
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "try { Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',([char]34 + $env:FANDESK_AUTOSTART_SCRIPT + [char]34)) -ErrorAction Stop } catch { Write-Host ('提权失败或已取消：' + $_.Exception.Message); exit 1 }"
set "EXITCODE=%errorlevel%"
if not "%EXITCODE%"=="0" echo 提权失败或用户取消了 UAC 请求（退出码 %EXITCODE%）。
exit /b %EXITCODE%
