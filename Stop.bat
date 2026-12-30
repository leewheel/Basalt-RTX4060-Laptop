@echo off
setlocal EnableExtensions
title Stop Basalt-RTX40
set "PORT=8090"

echo ============================================================
echo   Stop Basalt-RTX40 - Qwen4-35B-A3B Unbound
echo ============================================================
echo.

set "PID="
for /f "tokens=5" %%a in ('netstat -ano -p tcp ^| findstr /R /C:":%PORT% .*LISTENING"') do set "PID=%%a"

if not defined PID (
    taskkill /IM basalt.exe /F >nul 2>&1
    echo [信息] 没有发现占用端口 %PORT% 的 Basalt 服务，服务可能已经停止。
    pause
    exit /b 0
)

echo [信息] 正在停止 Basalt 服务（PID %PID%）...
taskkill /PID %PID% /T /F >nul 2>&1
taskkill /IM basalt.exe /F >nul 2>&1

rem 等待端口释放（最多约 10 秒）
for /L %%i in (1,1,10) do (
    netstat -ano -p tcp | findstr /R /C:":%PORT% .*LISTENING" >nul
    if errorlevel 1 goto stopped
    ping -n 2 127.0.0.1 >nul
)

echo [警告] 进程已结束，但端口 %PORT% 仍处于监听状态，请检查是否有其他程序占用。
pause
exit /b 1

:stopped
echo [信息] Basalt 服务已停止，端口 %PORT% 已释放。
pause
exit /b 0