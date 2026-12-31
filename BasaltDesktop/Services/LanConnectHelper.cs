using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using BasaltDesktop.Models;

namespace BasaltDesktop.Services;

/// <summary>可供选择的连接地址项（局域网 / ZeroTier 异地组网 / 本机回环）。</summary>
public sealed record LanOption(string Ip, string Display, string ShortDisplay, string Hint, int Priority)
{
    public override string ToString() => Display;
}

public static class LanConnectHelper
{
    private static string[] VirtualKeywords =
    {
        "VMware", "VMnet", "vEthernet", "Hyper-V", "VirtualBox", "Npcap", "TAP-", "WSL", "Docker", "DriveSim", "Bluetooth"
    };

    public static List<LanOption> GetLanOptions()
    {
        var list = new List<LanOption>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                string name = nic.Name ?? "";
                string desc = nic.Description ?? "";
                bool isZeroTier = (name + " " + desc).IndexOf("ZeroTier", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isVirtual = !isZeroTier && VirtualKeywords.Any(k =>
                    (name + " " + desc).IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
                bool hasGateway = nic.GetIPProperties().GatewayAddresses.Count > 0;
                bool isWifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;

                    if (isZeroTier)
                    {
                        list.Add(new LanOption(ip,
                            $"{ip} · ZeroTier 异地组网",
                            $"ZeroTier {ip}",
                            "不在同一局域网时，对方加入同一 ZeroTier 网络后可用此地址", 20));
                    }
                    else if (!isVirtual)
                    {
                        int prio = isWifi ? (hasGateway ? 1 : 4) : (hasGateway ? 2 : 10);
                        string kind = isWifi ? "Wi-Fi 局域网" : (hasGateway ? "有线局域网" : "局域网网卡");
                        string tag = isWifi ? "Wi-Fi" : "有线";
                        list.Add(new LanOption(ip,
                            $"{ip} · {kind}（{name}）",
                            $"{tag} {ip}",
                            "同一 Wi-Fi / 局域网内的手机、平板、其它电脑使用此地址", prio));
                    }
                }
            }
        }
        catch { }

        list.Add(new LanOption("127.0.0.1", "127.0.0.1 · 本机回环（仅本机可用）", "本机 127.0.0.1", "仅本机自己调用使用，其它设备无法连接", 90));

        // 按优先级与 IP 去重排序
        var dedup = new Dictionary<string, LanOption>(StringComparer.Ordinal);
        foreach (var item in list.OrderBy(x => x.Priority).ThenBy(x => x.Ip))
            if (!dedup.ContainsKey(item.Ip)) dedup[item.Ip] = item;
        return dedup.Values.OrderBy(x => x.Priority).ThenBy(x => x.Ip).ToList();
    }

    public static string PickDefaultIp(List<LanOption> options)
    {
        var lan = options.FirstOrDefault(o => o.Priority <= 10);
        return (lan ?? options.FirstOrDefault(o => o.Ip != "127.0.0.1") ?? options.FirstOrDefault())?.Ip ?? "127.0.0.1";
    }

    public static int ResolvePort(ConfigOption? cfg)
    {
        try
        {
            if (cfg != null && File.Exists(cfg.FullPath))
            {
                var doc = ConfigDocument.Load(cfg.FullPath);
                if (doc.Root["server"] is JsonObject srv && srv["port"] is JsonValue pv && pv.TryGetValue<int>(out var p) && p > 0)
                    return p;
            }
        }
        catch { }
        if (cfg != null && cfg.Port > 0) return cfg.Port;
        return App.Api.Port > 0 ? App.Api.Port : 8090;
    }

    public static string ReadServerHost(string? configFullPath)
    {
        try
        {
            if (!string.IsNullOrEmpty(configFullPath) && File.Exists(configFullPath))
            {
                var doc = ConfigDocument.Load(configFullPath);
                if (doc.Root["server"] is JsonObject srv && srv["host"] is JsonValue hv && hv.TryGetValue<string>(out var h) && !string.IsNullOrWhiteSpace(h))
                    return h.Trim();
            }
        }
        catch { }
        return "0.0.0.0";
    }

    public static bool SetServerHostLan(string configFullPath)
    {
        var doc = ConfigDocument.Load(configFullPath);
        if (doc.Root["server"] is not JsonObject srv)
        {
            srv = new JsonObject();
            doc.Root["server"] = srv;
        }
        srv["host"] = "0.0.0.0";
        doc.Save();
        return true;
    }

    public static string ResolveModelName(ConfigOption? cfg)
    {
        if (App.Server.State == EngineState.Ready && !string.IsNullOrWhiteSpace(App.Server.Health?.Model))
            return App.Server.Health!.Model;
        if (!string.IsNullOrWhiteSpace(cfg?.Alias)) return cfg.Alias;
        return App.Configs.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Alias))?.Alias ?? "default";
    }

    public static (bool PortListening, bool ListenAny, bool ListenLoopback) GetListenerStatus(int port)
    {
        try
        {
            var eps = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            bool any = false, loop = false, listening = false;
            foreach (var ep in eps)
            {
                if (ep.Port != port) continue;
                listening = true;
                if (ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any)) any = true;
                if (IPAddress.IsLoopback(ep.Address)) loop = true;
            }
            return (listening, any, loop);
        }
        catch { return (false, true, false); }
    }

    private static int _fwCheckedPort;
    private static DateTime _fwCheckedAt = DateTime.MinValue;
    private static (bool Allowed, string Text) _fwCached = (true, "检查中…");

    public static async Task<(bool Allowed, string Text)> CheckFirewallAsync(int port, bool force = false)
    {
        if (!force && _fwCheckedPort == port && (DateTime.UtcNow - _fwCheckedAt).TotalSeconds < 20)
            return _fwCached;
        var res = await Task.Run(() =>
        {
            try
            {
                var t = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (t == null) return (true, $"防火墙规则无法自动读取（端口 {port}）");
                dynamic policy = Activator.CreateInstance(t)!;
                dynamic rules = policy.Rules;
                foreach (dynamic rule in rules)
                {
                    try
                    {
                        // Direction: 1=Inbound, Action: 1=Allow
                        if ((int)rule.Direction != 1 || !(bool)rule.Enabled || (int)rule.Action != 1) continue;
                        string proto = "";
                        try { int p = (int)rule.Protocol; if (p == 6 || p == 256) proto = "TCP"; } catch { }
                        if (proto == "TCP" || proto == "")
                        {
                            string lp = Convert.ToString(rule.LocalPorts) ?? "";
                            if (string.IsNullOrWhiteSpace(lp) || lp == "*") return (true, $"防火墙已放行 TCP {port}");
                            foreach (var part in lp.Split(','))
                            {
                                var s = part.Trim();
                                if (s == port.ToString()) return (true, $"防火墙已放行 TCP {port}");
                                var idx = s.IndexOf('-');
                                if (idx > 0 && int.TryParse(s[..idx], out var a) && int.TryParse(s[(idx + 1)..], out var b) && port >= a && port <= b)
                                    return (true, $"防火墙已放行 TCP {port}");
                            }
                        }
                    }
                    catch { }
                }
                return (false, $"未检测到 TCP {port} 入站放行规则（异地连不上时可点右侧放行）");
            }
            catch { return (true, $"防火墙状态读取跳过（端口 {port}）"); }
        });
        _fwCheckedPort = port;
        _fwCheckedAt = DateTime.UtcNow;
        _fwCached = res;
        return res;
    }

    public static async Task<(bool Ok, string Msg)> AllowFirewallAsync(int port)
    {
        try
        {
            string ps = $"if (-not (Get-NetFirewallRule -DisplayName 'Basalt LAN TCP {port}' -ErrorAction SilentlyContinue)) {{ New-NetFirewallRule -DisplayName 'Basalt LAN TCP {port}' -Direction Inbound -Action Allow -Protocol TCP -LocalPort {port} -Profile Private,Public -Enabled True | Out-Null }} else {{ Set-NetFirewallRule -DisplayName 'Basalt LAN TCP {port}' -Enabled True -Action Allow -Profile Private,Public | Out-Null }}";
            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{ps}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            var p = Process.Start(psi);
            if (p != null) await p.WaitForExitAsync().ConfigureAwait(false);
            _fwCheckedAt = DateTime.MinValue;
            var st = await CheckFirewallAsync(port, true);
            return (true, st.Allowed ? $"防火墙已放行 TCP {port} ✓" : "已提交防火墙设置");
        }
        catch (Exception ex)
        {
            return (false, ex is System.ComponentModel.Win32Exception ? "已取消管理员授权，未修改防火墙" : "防火墙设置失败：" + ex.Message);
        }
    }

    /// <summary>一键处理「本机开启代理（系统代理或 TUN）后局域网连不上本模型服务」的冲突，保留用户原有代理设置。</summary>
    public static async Task<(bool Ok, string Msg)> FixProxyLanCoexistAsync(int port)
    {
        string psFile = Path.Combine(Path.GetTempPath(), $"basalt-fix-proxy-lan-{Guid.NewGuid():N}.ps1");
        string outFile = Path.Combine(Path.GetTempPath(), $"basalt-fix-proxy-lan-{Guid.NewGuid():N}.json");
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            File.WriteAllText(psFile, BuildProxyLanScript(), new System.Text.UTF8Encoding(true)); // UTF-8 BOM：PS 5.1 必需，否则按 GBK 解析中文报错

            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{psFile}\" -Port {port} -AppDataDir \"{appData}\" -OutFile \"{outFile}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            var p = Process.Start(psi);
            if (p == null) return (false, "未能启动修复程序");
            await p.WaitForExitAsync().ConfigureAwait(false);

            if (!File.Exists(outFile))
                return (false, "未完成代理共存修复（已取消管理员授权或脚本异常退出）");

            string json = await File.ReadAllTextAsync(outFile).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string S(string name) => r.TryGetProperty(name, out var el) ? el.GetString() ?? "" : "";
            bool B(string name) => r.TryGetProperty(name, out var el) && (el.ValueKind == JsonValueKind.True || (el.ValueKind == JsonValueKind.String && el.GetString() == "True"));

            var lines = new List<string>();
            foreach (var k in new[] { "Firewall", "WinInetBypass", "NoProxy", "ClashTun" })
                if (S(k).Length > 0) lines.Add("✓ " + S(k));

            string note = B("TunActive")
                ? "检测到 TUN 虚拟网卡路由当前处于启用状态：已写入排除规则，请在 Clash Verge 里把「TUN 模式」关闭再开启一次（或重启 Clash）使新路由排除生效。"
                : "当前 TUN 未启用；以后开启 Clash 系统代理或 TUN 都不会再劫持局域网地址。";

            _fwCheckedAt = DateTime.MinValue;
            string summary = string.Join("\n", lines) + "\n" + note;
            return (true, summary);
        }
        catch (Exception ex)
        {
            return (false, ex is System.ComponentModel.Win32Exception ? "已取消管理员授权，未修改系统设置" : "代理共存修复失败：" + ex.Message);
        }
        finally
        {
            try { if (File.Exists(psFile)) File.Delete(psFile); } catch { }
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
        }
    }

    private static string BuildProxyLanScript() => @"param([int]$Port, [string]$AppDataDir, [string]$OutFile)
$ErrorActionPreference = 'Stop'
$res = [ordered]@{ Firewall = ''; WinInetBypass = ''; NoProxy = ''; ClashTun = ''; TunActive = $false }

# 1) 防火墙放行
$ruleName = ""Basalt LAN TCP $Port""
try {
    $r = Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue
    if ($r -and ($r | Where-Object { $_.Enabled -eq 'True' })) {
        $res.Firewall = ""防火墙 TCP $Port 入站放行规则已存在且启用（无需重复修改）""
    } else {
        if ($r) { Set-NetFirewallRule -DisplayName $ruleName -Enabled True -Action Allow -Direction Inbound -Profile Private,Public }
        else { New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -Profile Private,Public -Enabled True | Out-Null }
        $res.Firewall = ""已放行防火墙 TCP $Port（专用 + 公用网络配置文件）""
    }
} catch { $res.Firewall = ""防火墙未放行 TCP $Port（可在管理员窗口运行 GUI 的「放行防火墙」按钮）"" }

# 2) 系统代理（WinINET）局域网/回环绕过，不关闭用户系统代理
try {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
    $cur = (Get-ItemProperty -Path $key -Name ProxyOverride -ErrorAction SilentlyContinue).ProxyOverride
    $list = New-Object System.Collections.Generic.List[string]
    if ($cur) { foreach ($p in ($cur -split ';')) { $t = $p.Trim(); if ($t -and -not ($list | Where-Object { $_.ToLower() -eq $t.ToLower() })) { $list.Add($t) } } }
    $need = @('localhost', '127.0.0.1', '127.*', '192.168.*', '10.*', '<local>')
    for ($i = 16; $i -le 31; $i++) { $need += ""172.$i.*"" }
    $added = $false
    foreach ($n in $need) {
        if (-not ($list | Where-Object { $_.ToLower() -eq $n.ToLower() })) { $list.Add($n); $added = $true }
    }
    if ($added) { Set-ItemProperty -Path $key -Name ProxyOverride -Value ($list -join ';') }
    Add-Type -Namespace WinInetRefresh -Name NativeMethods -MemberDefinition '[DllImport(""wininet.dll"", SetLastError=true)] public static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);' -ErrorAction SilentlyContinue
    [WinInetRefresh.NativeMethods]::InternetSetOption([IntPtr]::Zero, 39, [IntPtr]::Zero, 0) | Out-Null
    [WinInetRefresh.NativeMethods]::InternetSetOption([IntPtr]::Zero, 37, [IntPtr]::Zero, 0) | Out-Null
    $res.WinInetBypass = '系统代理已设置本机/局域网地址绕过（代理本身保持开启，不影响科学上网）'
} catch { $res.WinInetBypass = ""WinINET 绕过列表设置失败：$($_.Exception.Message)"" }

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
} catch { $res.NoProxy = ""NO_PROXY 设置失败：$($_.Exception.Message)"" }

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
                foreach ($c in $cidrs) { $lines.Add(""    - $c"") }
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
                    foreach ($c in $cidrs) { $blockLines += ""    - $c"" }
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
                    foreach ($c in $cidrs) { if ($existingText -notmatch [regex]::Escape($c)) { $toAdd += ""    - $c"" } }
                    if ($toAdd.Count -gt 0) { $lines.InsertRange($reIdx + 1, [string[]]$toAdd) }
                }
            }
            [System.IO.File]::WriteAllText($f, ($lines -join [char]10), (New-Object System.Text.UTF8Encoding($false)))
            $updated++
        }
        $res.ClashTun = ""已更新 Clash Verge 全局 Merge 与基础配置：TUN 模式排除全部私有/局域网网段（更新 $updated 个文件，原文件已备份）""
    } else {
        $res.ClashTun = '未检测到 Clash Verge 目录（跳过 TUN 配置写入；系统代理绕过已生效）'
    }
} catch { $res.ClashTun = ""Clash TUN 排除规则写入失败：$($_.Exception.Message)"" }

$res | ConvertTo-Json -Depth 3 | Out-File -FilePath $OutFile -Encoding utf8
";

    public static string FormatFullInfo(string ip, int port, string model, string key)
    {
        string root = $"http://{ip}:{port}";
        string sb = new System.Text.StringBuilder()
            .AppendLine("【模型服务远程连接信息】")
            .AppendLine($"模型名称 (model): {model}")
            .AppendLine($"接口地址 (OpenAI Base URL): {root}/v1")
            .AppendLine($"Anthropic 接口地址 (Base URL): {root}")
            .AppendLine($"端口 (Port): {port}")
            .AppendLine($"API Key: {(key.Length > 0 ? key : "（未设置，无需填写）")}")
            .AppendLine($"完整端点: POST {root}/v1/chat/completions (OpenAI) / POST {root}/v1/messages (Anthropic)")
            .AppendLine($"请求头: {(key.Length > 0 ? $"Authorization: Bearer {key}" : "无")} (Anthropic 用 x-api-key)")
            .AppendLine($"控制台 / 统计面板: {root}/")
            .AppendLine("注意: 若连接失败，请确认对方与本机在同一局域网，或已加入同一 ZeroTier 异地组网。")
            .ToString();
        return sb;
    }

    public static string FormatCurl(string ip, int port, string model, string key)
    {
        string auth = key.Length > 0 ? $"-H \"Authorization: Bearer {key}\" " : "";
        return $"curl http://{ip}:{port}/v1/chat/completions -H \"Content-Type: application/json\" {auth}-d \"{{\\\"model\\\":\\\"{model}\\\",\\\"messages\\\":[{{\\\"role\\\":\\\"user\\\",\\\"content\\\":\\\"你好\\\"}}]}}\"";
    }

    public static string FormatPython(string ip, int port, string model, string key)
    {
        return $"from openai import OpenAI\n\nclient = OpenAI(\n    base_url=\"http://{ip}:{port}/v1\",\n    api_key=\"{(key.Length > 0 ? key : "none")}\",\n)\nresp = client.chat.completions.create(\n    model=\"{model}\",\n    messages=[{{\"role\": \"user\", \"content\": \"你好\"}}],\n)\nprint(resp.choices[0].message.content)";
    }
}
