using System.Diagnostics;
using System.Text;
using BasaltDesktop.Models;

namespace BasaltDesktop.Services;

public enum EngineState { Stopped, Starting, Loading, Ready, Stopping, Error }

public sealed class BasaltServer : IDisposable
{
    private readonly BasaltApi _api;
    private Process? _proc;
    private CancellationTokenSource? _pollCts;
    private readonly object _gate = new();
    private readonly List<string> _log = new();
    private const int MaxLogLines = 5000;

    public event Action? StateChanged;
    public event Action<string>? LogLine;

    public EngineState State { get; private set; } = EngineState.Stopped;
    public string StatusDetail { get; private set; } = "引擎未运行";
    public HealthInfo? Health { get; private set; }
    public bool External { get; private set; }
    public string Version { get; private set; } = "";
    public ConfigOption? CurrentConfig { get; private set; }

    public bool OwnedRunning
    {
        get { lock (_gate) return _proc != null && !_proc.HasExited; }
    }

    public const string BrandName = "leewheel-RTX4060Laptop";

    // Extract the engine's own version (e.g. v0.3.21.4060laptop) without mixing it into the project name.
    public static string FormatEngineVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        foreach (var prefix in new[] { "leewheel-", "Basalt-RTX40-" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(prefix.Length);
                break;
            }
        }
        return s;
    }

    public BasaltServer(BasaltApi api) { _api = api; }

    public async Task ProbeVersionAsync()
    {
        try
        {
            if (!File.Exists(AppPaths.ExePath)) return;
            var psi = new ProcessStartInfo(AppPaths.ExePath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--version");
            using var p = Process.Start(psi);
            if (p == null) return;
            var t = await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await p.WaitForExitAsync().ConfigureAwait(false);
            var line = t.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(line)) Version = line;
        }
        catch { /* ignore */ }
    }

    public string[] SnapshotLogs()
    {
        lock (_log) return _log.ToArray();
    }

    public void ClearLogs()
    {
        lock (_log) _log.Clear();
    }

    private void AddLog(string line)
    {
        lock (_log)
        {
            _log.Add(line);
            if (_log.Count > MaxLogLines) _log.RemoveRange(0, _log.Count - MaxLogLines);
        }
        LogLine?.Invoke(line);
    }

    private void UpdateState(EngineState s, string detail, bool forceNotify = false)
    {
        bool changed = State != s || StatusDetail != detail;
        State = s;
        StatusDetail = detail;
        if (changed || forceNotify) StateChanged?.Invoke();
    }

    public async Task StartAsync(ConfigOption cfg)
    {
        if (State is EngineState.Starting or EngineState.Loading or EngineState.Ready or EngineState.Stopping) return;
        CurrentConfig = cfg;
        _api.Port = cfg.Port;
        _api.ApiKey = AppPaths.ReadApiKey();

        // 端口上已经有 Basalt 服务：直接接管
        var h = await _api.GetHealthAsync().ConfigureAwait(false);
        if (h != null && h.Ok)
        {
            External = true;
            Health = h;
            UpdateState(h.Loaded ? EngineState.Ready : (h.Loading ? EngineState.Loading : EngineState.Starting), "");
            StartPolling();
            return;
        }

        if (!File.Exists(AppPaths.ExePath))
        {
            UpdateState(EngineState.Error, $"找不到引擎可执行文件：{AppPaths.ExePath}");
            return;
        }

        // 独立日志文件 + 脱离 GUI 管道的启动方式：即使 GUI 被强制关闭/崩溃，也不会弄断 serve 的日志管道导致请求崩溃。
        string logDir = Path.Combine(AppPaths.RootDir, "logs");
        Directory.CreateDirectory(logDir);
        string stdoutFile = Path.Combine(logDir, "gui-serve-stdout.log");
        string stderrFile = Path.Combine(logDir, "gui-serve-stderr.log");
        string scriptPath = Path.Combine(logDir, "run-gui-serve.cmd");
        string apiKeyArg = File.Exists(AppPaths.ApiKeyFile) ? $" --api-key-file \"{AppPaths.ApiKeyFile}\"" : "";
        var sbCmd = new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine($"\"{AppPaths.ExePath}\" serve --config \"{cfg.FullPath}\"{apiKeyArg} 1>>\"{stdoutFile}\" 2>>\"{stderrFile}\"");
        File.WriteAllText(scriptPath, sbCmd.ToString(), new UTF8Encoding(false));
        try { File.WriteAllText(stdoutFile, ""); File.WriteAllText(stderrFile, ""); } catch { }
        _stdoutLogFile = stdoutFile;
        _stderrLogFile = stderrFile;
        _stdoutLogPos = 0;
        _stderrLogPos = 0;

        var psi = new ProcessStartInfo("cmd.exe")
        {
            WorkingDirectory = AppPaths.RootDir,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(scriptPath);

        try
        {
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.Exited += (_, _) => OnProcessExited(proc);

            lock (_gate) { _proc = proc; }
            External = false;
            Health = null;
            proc.Start();
            UpdateState(EngineState.Starting, "正在启动引擎进程…");
            StartPolling();
        }
        catch (Exception ex)
        {
            UpdateState(EngineState.Error, "启动失败：" + ex.Message);
        }
    }

    private void OnProcessExited(Process proc)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(proc, _proc)) return;
        }
        if (State is EngineState.Stopping or EngineState.Stopped) return;
        int code = 0;
        try { code = proc.ExitCode; } catch { }
        Health = null;
        External = false;
        UpdateState(EngineState.Error, $"引擎进程已意外退出（退出码 {code}），请查看日志");
    }

    private void StartPolling()
    {
        _pollCts?.Cancel();
        _pollCts = new CancellationTokenSource();
        var ct = _pollCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try { await PollOnceAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch { /* keep polling */ }
                try { await Task.Delay(700, ct).ConfigureAwait(false); } catch { break; }
            }
        });
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        if (State is EngineState.Stopping or EngineState.Stopped) return;
        var h = await _api.GetHealthAsync(ct).ConfigureAwait(false);
        Process? proc;
        lock (_gate) proc = _proc;

        TailServeLog(_stdoutLogFile, ref _stdoutLogPos);
        TailServeLog(_stderrLogFile, ref _stderrLogPos, "[stderr] ");

        if (h != null && h.Ok)
        {
            bool healthChanged = Health == null || Health.Loaded != h.Loaded || Health.Loading != h.Loading ||
                                 Health.Model != h.Model || Health.Percent != h.Percent || Health.MaxContext != h.MaxContext;
            Health = h;
            if (h.Loaded) UpdateState(EngineState.Ready, "", healthChanged);
            else if (h.Loading) UpdateState(EngineState.Loading, h.Percent is double pc ? $"正在加载模型 {pc:0}%" : "正在加载模型…", healthChanged);
            else UpdateState(EngineState.Starting, "服务已监听，等待模型加载…", healthChanged);
        }
        else
        {
            if (proc != null)
            {
                bool exited = false;
                try { exited = proc.HasExited; } catch { exited = true; }
                if (exited)
                {
                    if (State is not (EngineState.Stopping or EngineState.Stopped))
                    {
                        int code = 0;
                        try { code = proc.ExitCode; } catch { }
                        Health = null;
                        UpdateState(EngineState.Error, $"引擎进程已退出（退出码 {code}），请查看日志");
                    }
                    _pollCts?.Cancel();
                }
            }
            else
            {
                // 接管的外部服务已经消失
                Health = null;
                External = false;
                UpdateState(EngineState.Stopped, "引擎未运行");
                _pollCts?.Cancel();
            }
        }
    }

    private string? _stdoutLogFile, _stderrLogFile;
    private long _stdoutLogPos, _stderrLogPos;

    private void TailServeLog(string? path, ref long pos, string prefix = "")
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < pos) pos = 0;
            fs.Seek(pos, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8, true, 4096, leaveOpen: true);
            string? line;
            int count = 0;
            while ((line = sr.ReadLine()) != null && count < 300)
            {
                if (line.Length > 0) AddLog(prefix + line);
                count++;
            }
            pos = fs.Position;
        }
        catch { }
    }

    public async Task StopAsync()
    {
        if (State is EngineState.Stopped or EngineState.Stopping) return;
        UpdateState(EngineState.Stopping, "正在停止引擎…");
        _pollCts?.Cancel();

        await _api.ShutdownAsync().ConfigureAwait(false);

        Process? proc;
        lock (_gate) proc = _proc;
        if (proc != null)
        {
            try
            {
                using var cts = new CancellationTokenSource(9000);
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch { /* timeout -> kill */ }
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    using var cts2 = new CancellationTokenSource(4000);
                    await proc.WaitForExitAsync(cts2.Token).ConfigureAwait(false);
                }
            }
            catch { /* ignore */ }
            lock (_gate) { if (ReferenceEquals(_proc, proc)) _proc = null; }
            try { proc.Dispose(); } catch { }
        }
        else
        {
            // 接管的外部服务：等待端口释放
            for (int i = 0; i < 25; i++)
            {
                if (await _api.GetHealthAsync().ConfigureAwait(false) == null) break;
                await Task.Delay(400).ConfigureAwait(false);
            }
        }

        Health = null;
        External = false;
        UpdateState(EngineState.Stopped, "引擎未运行");
    }

    public async Task RestartAsync(ConfigOption cfg)
    {
        await StopAsync().ConfigureAwait(false);
        // 等待端口彻底释放
        for (int i = 0; i < 20; i++)
        {
            var h = await _api.GetHealthAsync().ConfigureAwait(false);
            if (h == null) break;
            await Task.Delay(300).ConfigureAwait(false);
        }
        await StartAsync(cfg).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _pollCts?.Cancel();
        Process? proc;
        lock (_gate) { proc = _proc; _proc = null; }
        if (proc != null)
        {
            try
            {
                if (App.Settings.StopServerOnExit && !proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { proc.Dispose(); } catch { }
        }
    }
}