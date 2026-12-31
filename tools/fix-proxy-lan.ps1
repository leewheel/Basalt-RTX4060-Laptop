#requires -Version 5.1
<#
.SYNOPSIS
    Basalt 局域网访问与系统代理 / Clash TUN 共存一键修复脚本
.DESCRIPTION
    1. 放行 Windows 防火墙 TCP 端口（默认 8090，专用 + 公用网络）
    2. 为 WinINet 系统代理（Clash/v2rayN 等）补齐局域网与回环绕过地址，不关闭代理本身
    3. 合并用户级 NO_PROXY / no_proxy 环境变量，使 Python / Node / curl 客户端绕过本机局域网地址
    4. 为 Clash Verge 全局 Merge.yaml 与基础 config.yaml 写入 tun.route-exclude-address，防止开启 TUN 后私有网段被隧道劫持
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\fix-proxy-lan.ps1 -Port 8090
#>
param(
    [int]$Port = 8090,
    [switch]$NoElevate,
    [switch]$ElevatedChild
)

$ErrorActionPreference = 'Stop'

if (-not $NoElevate -and -not $ElevatedChild) {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) {
        Write-Host "请求管理员权限以配置防火墙规则（会弹出 UAC 确认框）..." -ForegroundColor Cyan
        Start-Process powershell.exe -Verb RunAs -ArgumentList @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"",
            '-Port', "$Port", '-ElevatedChild'
        )
        exit 0
    }
}

$AppDataDir = $env:APPDATA
$OutFile = Join-Path $env:TEMP ("basalt-proxy-lan-" + [Guid]::NewGuid().ToString('N') + '.json')

try {
    $ErrorActionPreference = 'Stop'
    $res = [ordered]@{ Firewall = ''; WinInetBypass = ''; NoProxy = ''; ClashTun = ''; TunActive = $false }

    # 1) 防火墙放行
    $ruleName = "Basalt LAN TCP $Port"
    try {
        $r = Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue
        if ($r -and ($r | Where-Object { $_.Enabled -eq 'True' })) {
            $res.Firewall = "防火墙 TCP $Port 入站放行规则已存在且启用（无需重复修改）"
        } else {
            if ($r) { Set-NetFirewallRule -DisplayName $ruleName -Enabled True -Action Allow -Direction Inbound -Profile Private,Public }
            else { New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -Profile Private,Public -Enabled True | Out-Null }
            $res.Firewall = "已放行防火墙 TCP $Port（专用 + 公用网络配置文件）"
        }
    } catch { $res.Firewall = "防火墙未放行 TCP $Port（可在管理员窗口运行 GUI 的「放行防火墙」按钮）" }

    # 2) 系统代理（WinINET）局域网/回环绕过，不关闭用户系统代理
    try {
        $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
        $cur = (Get-ItemProperty -Path $key -Name ProxyOverride -ErrorAction SilentlyContinue).ProxyOverride
        $list = New-Object System.Collections.Generic.List[string]
        if ($cur) { foreach ($p in ($cur -split ';')) { $t = $p.Trim(); if ($t -and -not ($list | Where-Object { $_.ToLower() -eq $t.ToLower() })) { $list.Add($t) } } }
        $need = @('localhost', '127.0.0.1', '127.*', '192.168.*', '10.*', '<local>')
        for ($i = 16; $i -le 31; $i++) { $need += "172.$i.*" }
        $added = $false
        foreach ($n in $need) {
            if (-not ($list | Where-Object { $_.ToLower() -eq $n.ToLower() })) { $list.Add($n); $added = $true }
        }
        if ($added) { Set-ItemProperty -Path $key -Name ProxyOverride -Value ($list -join ';') }
        Add-Type -Namespace WinInetRefresh -Name NativeMethods -MemberDefinition '[DllImport("wininet.dll", SetLastError=true)] public static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);' -ErrorAction SilentlyContinue
        [WinInetRefresh.NativeMethods]::InternetSetOption([IntPtr]::Zero, 39, [IntPtr]::Zero, 0) | Out-Null
        [WinInetRefresh.NativeMethods]::InternetSetOption([IntPtr]::Zero, 37, [IntPtr]::Zero, 0) | Out-Null
        $res.WinInetBypass = '系统代理已设置本机/局域网地址绕过（代理本身保持开启，不影响科学上网）'
    } catch { $res.WinInetBypass = "WinINET 绕过列表设置失败：$($_.Exception.Message)" }

    # 3) NO_PROXY 环境变量（供 Python requests/httpx、Node、curl 等使用）
    try {
        $ips = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -notlike '169.254.*' -and $_.IPAddress -ne '0.0.0.0' } | ForEach-Object { $_.IPAddress }
        $noList = New-Object System.Collections.Generic.List[string]
        $rawNo = [Environment]::GetEnvironmentVariable('NO_PROXY', 'User')
        if (-not $rawNo) { $rawNo = [Environment]::GetEnvironmentVariable('no_proxy', 'User') }
        if ($rawNo) { foreach ($p in ($rawNo -split ',')) { $t = $p.Trim(); if ($t -and -not $noList.Contains($t)) { $noList.Add($t) } } }
        foreach ($needIp in (@('localhost', '127.0.0.1', '::1') + @($ips))) {
            if (-not $noList.Contains($needIp)) { $noList.Add($needIp) }
        }
        $noStr = $noList -join ','
        [Environment]::SetEnvironmentVariable('NO_PROXY', $noStr, 'User')
        [Environment]::SetEnvironmentVariable('no_proxy', $noStr, 'User')
        $res.NoProxy = '已为用户环境变量 NO_PROXY/no_proxy 加入本机回环与局域网 IP（对新启动的客户端/服务生效）'
    } catch { $res.NoProxy = "NO_PROXY 设置失败：$($_.Exception.Message)" }

    # 4) Clash Verge TUN 排除私有/局域网路由（防止 TUN 网卡劫持 LAN 回程流量）
    try {
        $tunRoutes = Get-NetRoute -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.DestinationPrefix -in @('0.0.0.0/1', '128.0.0.0/1') }
        $res.TunActive = [bool]($tunRoutes)

        $clashDir = Join-Path $AppDataDir 'io.github.clash-verge-rev.clash-verge-rev'
        if (Test-Path $clashDir) {
            $cidrs = @('10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16', '100.64.0.0/10', '169.254.0.0/16', '127.0.0.0/8')
            $targets = @((Join-Path $clashDir 'profiles\Merge.yaml'), (Join-Path $clashDir 'config.yaml'))
            $updated = 0
            foreach ($f in $targets) {
                if (-not (Test-Path $f)) { continue }
                $text = [System.IO.File]::ReadAllText($f)
                if (-not $text.Trim()) { continue }
                $bak = $f + '.bak-basalt-lan'
                if (-not (Test-Path $bak)) { [System.IO.File]::WriteAllText($bak, $text, (New-Object System.Text.UTF8Encoding($false))) }

                $lines = New-Object System.Collections.Generic.List[string]
                $lines.AddRange([string[]][System.IO.File]::ReadAllLines($f))

                $tunIdx = -1
                for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match '^tun:\s*$') { $tunIdx = $i; break } }
                if ($tunIdx -lt 0) {
                    while ($lines.Count -gt 0 -and [string]::IsNullOrWhiteSpace($lines[$lines.Count - 1])) { $lines.RemoveAt($lines.Count - 1) }
                    $lines.Add('tun:')
                    $lines.Add('  route-exclude-address:')
                    foreach ($c in $cidrs) { $lines.Add("    - $c") }
                } else {
                    $blockEnd = $lines.Count
                    for ($i = $tunIdx + 1; $i -lt $lines.Count; $i++) {
                        $ln = $lines[$i]
                        if ($ln -match '^\S') { $blockEnd = $i; break }
                    }
                    $reIdx = -1
                    for ($i = $tunIdx + 1; $i -lt $blockEnd; $i++) { if ($lines[$i] -match '^\s+route-exclude-address:\s*$') { $reIdx = $i; break } }
                    if ($reIdx -lt 0) {
                        $blockLines = @('  route-exclude-address:')
                        foreach ($c in $cidrs) { $blockLines += "    - $c" }
                        $lines.InsertRange($blockEnd, [string[]]$blockLines)
                    } else {
                        $itemEnd = $blockEnd
                        for ($i = $reIdx + 1; $i -lt $blockEnd; $i++) {
                            $ln = $lines[$i]
                            if ($ln -match '^\s+-' -or [string]::IsNullOrWhiteSpace($ln)) { continue }
                            $itemEnd = $i; break
                        }
                        $existingText = ($lines[$reIdx..($itemEnd - 1)] -join [char]10)
                        $toAdd = @()
                        foreach ($c in $cidrs) { if ($existingText -notmatch [regex]::Escape($c)) { $toAdd += "    - $c" } }
                        if ($toAdd.Count -gt 0) { $lines.InsertRange($reIdx + 1, [string[]]$toAdd) }
                    }
                }
                [System.IO.File]::WriteAllText($f, ($lines -join [char]10), (New-Object System.Text.UTF8Encoding($false)))
                $updated++
            }
            $res.ClashTun = "已更新 Clash Verge 全局 Merge 与基础配置：TUN 模式排除全部私有/局域网网段（更新 $updated 个文件，原文件已备份）"
        } else {
            $res.ClashTun = '未检测到 Clash Verge 目录（跳过 TUN 配置写入；系统代理绕过已生效）'
        }
    } catch { $res.ClashTun = "Clash TUN 排除规则写入失败：$($_.Exception.Message)" }

    $res | ConvertTo-Json -Depth 3 | Out-File -FilePath $OutFile -Encoding utf8

    $r = Get-Content -Raw -Encoding UTF8 $OutFile | ConvertFrom-Json
    Write-Host ''
    Write-Host '=== Basalt 代理与局域网共存修复结果 ===' -ForegroundColor Cyan
    Write-Host ("防火墙：       " + $r.Firewall)
    Write-Host ("系统代理绕过： " + $r.WinInetBypass)
    Write-Host ("NO_PROXY：     " + $r.NoProxy)
    Write-Host ("Clash TUN：    " + $r.ClashTun)
    Write-Host ("TUN 当前启用： " + $r.TunActive)
    Write-Host ''
    if ($r.TunActive) {
        Write-Host '提示：检测到 TUN 正在启用，请在 Clash Verge 里把 TUN 关闭再开启一次使路由排除生效。' -ForegroundColor Yellow
    }
    Write-Host '提示：若局域网【另一台客户端电脑】自己也开着系统代理/TUN，请在它上面把本机局域网 IP 加入它的代理绕过列表（NO_PROXY）。' -ForegroundColor Yellow
    if (-not $NoElevate) { Read-Host '按回车关闭窗口' }
}
catch {
    Write-Host ("执行失败：" + $_.Exception.Message) -ForegroundColor Red
    if (-not $NoElevate) { Read-Host '按回车退出' }
    exit 1
}
finally {
    if (Test-Path $OutFile) { Remove-Item -LiteralPath $OutFile -Force -ErrorAction SilentlyContinue }
}