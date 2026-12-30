@echo off
setlocal EnableExtensions
title Basalt-RTX40 - Swift Heretic - Qwen4-35B-A3B
cd /d "%~dp0"

set "EXE=%~dp0basalt\bin\basalt.exe"
set "CFG=%~dp0basalt_config_swift.json"
set "MODEL=%~dp0models\Swift-Qwen4-35B-A3B-LiberShift-Basalt\Swift-Qwen4-35B-A3B-LiberShift-MXFP8.basalt"
set "URL=http://127.0.0.1:8090/"
set "HEALTH=http://127.0.0.1:8090/health"
set "ALIAS=swift"

echo ============================================================
echo   Basalt-RTX40  ^|  Swift Heretic - Qwen4-35B-A3B  ^|  RTX 4060 8GB
echo ============================================================
echo.

if not exist "%EXE%" goto missing_exe
if not exist "%CFG%" goto missing_cfg
if not exist "%MODEL%" goto missing_model

rem ---------- 已在运行则直接打开控制台 ----------
curl.exe -s -f --max-time 2 "%HEALTH%" >nul 2>&1
if not errorlevel 1 (
    curl.exe -s --max-time 2 "%HEALTH%" | findstr /I /C:"%ALIAS%" >nul
    if not errorlevel 1 (
        echo [信息] Basalt 当前运行的就是 Swift Heretic - Qwen4-35B-A3B，无需重复启动。
        echo        控制台: %URL%
        echo        API:    http://127.0.0.1:8090/v1
        echo        模型别名: %ALIAS%
        if /i not "%BASALT_NO_BROWSER%"=="1" start "" "%URL%"
        exit /b 0
    ) else (
        echo [提示] 8090 端口已有 Basalt 在运行，但不是 %ALIAS% 模型。
        echo        如需切换模型，请先运行 D:\0.Basalt\Stop.bat 停止当前服务。
        pause
        exit /b 1
    )
)

rem ---------- 端口被其他程序占用 ----------
netstat -ano -p tcp | findstr /R /C:":8090 .*LISTENING" >nul
if not errorlevel 1 (
    echo [错误] 端口 8090 已被其他程序占用，Basalt 无法启动：
    echo.
    netstat -ano -p tcp | findstr /R /C:":8090 .*LISTENING"
    echo.
    echo 请关闭上面 PID 对应的程序后重试。
    pause
    exit /b 1
)

echo [信息] 正在启动 Swift Heretic - Qwen4-35B-A3B ...
echo        首次加载约 1-3 分钟，请耐心等待。
echo        加载完成后访问：%URL%
echo        加载状态接口：%HEALTH%
echo        关闭本窗口即停止服务。
echo        密钥文件: %~dp0api_key.txt
for /f "usebackq delims=" %%k in ("%~dp0api_key.txt") do echo        Web/API 密钥: %%k
echo.

"%EXE%" serve --config "%CFG%" --api-key-file "%~dp0api_key.txt" %*

set "RC=%ERRORLEVEL%"
echo.
if not "%RC%"=="0" (
    echo [错误] Basalt 异常退出，退出代码 %RC%。请查看上方日志。
) else (
    echo [信息] Basalt 已停止。
)
pause
exit /b %RC%

:missing_exe
echo [错误] 找不到 basalt.exe：
echo        "%EXE%"
pause
exit /b 1

:missing_cfg
echo [错误] 找不到配置文件：
echo        "%CFG%"
pause
exit /b 1

:missing_model
echo [错误] 找不到模型文件：
echo        "%MODEL%"
echo        请确认模型已下载完成。
pause
exit /b 1