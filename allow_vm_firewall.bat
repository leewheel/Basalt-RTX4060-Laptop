@echo off
setlocal
title Allow Basalt RTX40 for VMware VMnet8
net session >nul 2>&1
if errorlevel 1 (
    echo Requesting administrator privileges...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
netsh advfirewall firewall delete rule name="Basalt RTX40 8090 (VMnet8)" >nul 2>&1
netsh advfirewall firewall add rule name="Basalt RTX40 8090 (VMnet8)" dir=in action=allow protocol=TCP localport=8090 remoteip=192.168.200.0/24 profile=any
if errorlevel 1 (
    echo [ERROR] Failed to add firewall rule.
    pause
    exit /b 1
)
echo [OK] Firewall rule added: allow inbound TCP 8090 from 192.168.200.0/24 only.
pause
exit /b 0