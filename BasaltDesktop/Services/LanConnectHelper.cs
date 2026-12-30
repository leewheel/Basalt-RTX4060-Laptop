using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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
