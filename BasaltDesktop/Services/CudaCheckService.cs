using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace BasaltDesktop.Services;

public sealed class CudaEnvReport
{
    public string EngineBinDir { get; set; } = "";
    public bool HasDriver { get; set; }
    public string GpuName { get; set; } = "";
    public string DriverVersion { get; set; } = "";
    public int DriverCudaRaw { get; set; }
    public string DriverCudaText => DriverCudaRaw >= 1000
        ? $"{DriverCudaRaw / 1000}.{(DriverCudaRaw % 1000) / 10}"
        : "未知";

    public int RequiredCudaMajor { get; set; } = 13;
    public int RequiredCudaMinor { get; set; } = 0;
    public int RequiredDriverCudaRaw => RequiredCudaMajor * 1000 + RequiredCudaMinor * 10;

    public List<string> MissingDlls { get; set; } = new();
    public List<string> FoundDlls { get; set; } = new();
    public bool RuntimeOk => MissingDlls.Count == 0;
    public bool DriverOk => HasDriver && DriverCudaRaw >= RequiredDriverCudaRaw;
    public bool AllOk => RuntimeOk && DriverOk;

    public string DriverDownloadUrl => "https://www.nvidia.cn/Download/index.aspx?lang=cn";

    public string StatusSummary
    {
        get
        {
            if (!HasDriver) return "未检测到可用的 NVIDIA 驱动（nvcuda.dll 未就绪），请安装或更新显卡驱动。";
            if (RuntimeOk && DriverOk) return $"CUDA 环境正常：驱动 {DriverVersion}（支持 CUDA {DriverCudaText}），引擎所需 CUDA {RequiredCudaMajor} 运行库已就绪。";
            if (RuntimeOk && !DriverOk && DriverCudaRaw > 0)
                return $"运行库已就绪，但驱动仅支持 CUDA {DriverCudaText}，低于所需的 CUDA {RequiredCudaMajor}.{RequiredCudaMinor}，请升级 NVIDIA 显卡驱动。";
            if (RuntimeOk && !DriverOk)
                return "运行库已就绪，未能确认驱动支持的 CUDA 版本；若引擎启动提示驱动版本不足，请点击下方按钮升级驱动。";
            return $"缺少引擎 CUDA {RequiredCudaMajor} 运行库文件：{string.Join("、", MissingDlls)}";
        }
    }
}

public static class CudaCheckService
{
    private const string RedistBaseUrl = "https://developer.download.nvidia.com/compute/cuda/redist/";
    // 与引擎编译所用 CUDA 13.3 工具链对应的官方 redist 清单
    private const string DefaultManifestUrl = RedistBaseUrl + "redistrib_13.3.0.json";

    public const string DriverDownloadUrl = "https://www.nvidia.cn/Download/index.aspx?lang=cn";

    [DllImport("nvcuda.dll", EntryPoint = "cuInit")]
    private static extern int cuInit(uint flags);

    [DllImport("nvcuda.dll", EntryPoint = "cuDriverGetVersion")]
    private static extern int cuDriverGetVersion(out int ver);

    public static string EngineBinDir => Path.GetDirectoryName(AppPaths.ExePath) ?? Path.Combine(AppPaths.RootDir, "basalt", "bin");

    public static string[] RequiredRuntimeDlls()
    {
        // 从引擎链接的 cudart DLL 名称推导主版本（如 cudart64_13.dll -> 13）
        int major = 13;
        try
        {
            var dir = EngineBinDir;
            if (Directory.Exists(dir))
            {
                var hit = Directory.EnumerateFiles(dir, "cudart64_*.dll").FirstOrDefault();
                if (hit != null)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(hit), @"cudart64_(\d+)\.dll", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (m.Success) major = int.Parse(m.Groups[1].Value);
                }
            }
        }
        catch { }
        if (major < 12) major = 13;
        return new[] { $"cudart64_{major}.dll", $"cublas64_{major}.dll", $"cublasLt64_{major}.dll" };
    }

    private static string? FindSmi()
    {
        var sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string[] candidates =
        {
            Path.Combine(sys32, "nvidia-smi.exe"),
            @"C:\Windows\System32\nvidia-smi.exe",
            @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe",
            "nvidia-smi.exe",
        };
        foreach (var c in candidates)
        {
            try { if (c.Contains('\\') && File.Exists(c)) return c; } catch { }
        }
        return "nvidia-smi.exe";
    }

    private static (string name, string driverVer) QuerySmiNameAndDriver()
    {
        string name = "", ver = "";
        try
        {
            var psi = new ProcessStartInfo(FindSmi()!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--query-gpu=name,driver_version");
            psi.ArgumentList.Add("--format=csv,noheader");
            using var p = Process.Start(psi);
            if (p != null)
            {
                var line = p.StandardOutput.ReadLine();
                if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } }
                if (!string.IsNullOrWhiteSpace(line))
                {
                    var parts = line.Split(',');
                    if (parts.Length >= 2)
                    {
                        name = parts[0].Trim();
                        ver = parts[1].Trim();
                    }
                }
            }
        }
        catch { }
        return (name, ver);
    }

    public static Task<CudaEnvReport> CheckAsync(string? binDirOverride = null) => Task.Run(() =>
    {
        var r = new CudaEnvReport { EngineBinDir = string.IsNullOrEmpty(binDirOverride) ? EngineBinDir : binDirOverride! };
        try
        {
            int initRc = cuInit(0);
            int drvVer = 0;
            int drvRc = initRc == 0 ? cuDriverGetVersion(out drvVer) : -1;
            r.HasDriver = (initRc == 0 && drvRc == 0 && drvVer > 0);
            r.DriverCudaRaw = r.HasDriver ? drvVer : 0;
        }
        catch { r.HasDriver = false; }

        var (gpuName, drvText) = QuerySmiNameAndDriver();
        r.GpuName = gpuName;
        r.DriverVersion = drvText;
        if (!r.HasDriver && !string.IsNullOrEmpty(gpuName) && !string.IsNullOrEmpty(drvText))
        {
            // nvcuda.dll 偶发初始化受限但 nvidia-smi 正常：保守认为有驱动，但驱动 CUDA 版本未知时不误报过旧
            r.HasDriver = true;
        }

        foreach (var dll in RequiredRuntimeDlls())
        {
            var p = Path.Combine(r.EngineBinDir, dll);
            if (File.Exists(p)) r.FoundDlls.Add(dll);
            else r.MissingDlls.Add(dll);
        }
        return r;
    });

    private static HttpClient CreateClient(int timeoutMinutes)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = true,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(timeoutMinutes) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BasaltDesktop-CudaCheck/1.0");
        return client;
    }

    private sealed class RedistEntry
    {
        public string Version { get; set; } = "";
        public string RelativePath { get; set; } = "";
        public string Sha256 { get; set; } = "";
    }

    private static async Task<RedistEntry?> ParseRedistEntryAsync(string manifestJson, string key)
    {
        using var doc = JsonDocument.Parse(manifestJson);
        if (!doc.RootElement.TryGetProperty(key, out var comp)) return null;
        JsonElement win = default;
        bool found = comp.TryGetProperty("windows-x86_64", out win) || comp.TryGetProperty("windows_x86_64", out win);
        if (!found) return null;
        string rel = win.TryGetProperty("relative_path", out var rp) ? rp.GetString() ?? "" : "";
        string sha = win.TryGetProperty("sha256", out var sp) ? sp.GetString() ?? "" : "";
        string ver = comp.TryGetProperty("version", out var vp) ? vp.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(rel)) return null;
        return new RedistEntry { RelativePath = rel, Sha256 = sha, Version = ver };
    }

    private static string? TryCopyFromLocalToolkit(string dllName, string destPath)
    {
        try
        {
            string cudaRoot = Environment.GetEnvironmentVariable("BASALT_CUDA_TOOLKIT_DIR")
                              ?? @"C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA";
            if (!Directory.Exists(cudaRoot)) return null;
            var dirs = (Path.GetFileName(cudaRoot.TrimEnd('\\')).StartsWith("v13", StringComparison.OrdinalIgnoreCase)
                    ? new[] { cudaRoot }
                    : Directory.GetDirectories(cudaRoot, "v13*")).OrderByDescending(d => d).ToArray();
            foreach (var d in dirs)
            {
                foreach (var sub in new[] { Path.Combine(d, "bin", "x64"), Path.Combine(d, "bin") })
                {
                    var src = Path.Combine(sub, dllName);
                    if (File.Exists(src))
                    {
                        CopyWithRetry(src, destPath);
                        return src;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static void CopyWithRetry(string src, string dst)
    {
        var tmp = dst + ".new";
        if (File.Exists(tmp)) File.Delete(tmp);
        File.Copy(src, tmp, true);
        File.Move(tmp, dst, true);
    }

    /// <summary>
    /// 若缺失引擎所需 CUDA 运行库，先从本机 CUDA 安装目录补齐；仍缺则从 NVIDIA 官方 redist 下载并校验 SHA-256 后解压补齐。
    /// 驱动过旧时不静默改驱动，由 UI 提示用户去官方驱动页升级。
    /// </summary>
    public static async Task<CudaEnvReport> EnsureRuntimeAsync(bool allowDownload, Action<string>? onProgress, CancellationToken ct = default, string? binDirOverride = null)
    {
        var report = await CheckAsync(binDirOverride).ConfigureAwait(false);
        if (report.MissingDlls.Count == 0 || !allowDownload) return report;

        var targetBin = report.EngineBinDir;
        Directory.CreateDirectory(targetBin);
        var stillMissing = new List<string>();
        foreach (var dll in report.MissingDlls)
        {
            ct.ThrowIfCancellationRequested();
            onProgress?.Invoke($"尝试从本机 CUDA 安装目录复制 {dll}...");
            var copied = TryCopyFromLocalToolkit(dll, Path.Combine(report.EngineBinDir, dll));
            if (copied == null) stillMissing.Add(dll);
            else onProgress?.Invoke($"已从 {copied} 补齐 {dll}");
        }
        if (stillMissing.Count == 0) return await CheckAsync(binDirOverride).ConfigureAwait(false);

        bool needCudart = stillMissing.Any(n => n.StartsWith("cudart", StringComparison.OrdinalIgnoreCase));
        bool needCublas = stillMissing.Any(n => n.StartsWith("cublas", StringComparison.OrdinalIgnoreCase));

        using var http = CreateClient(20);
        onProgress?.Invoke("正在获取 NVIDIA 官方 CUDA 运行库清单...");
        var manifestUrl = DefaultManifestUrl;
        string manifestJson;
        try
        {
            manifestJson = await http.GetStringAsync(manifestUrl, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"无法获取 NVIDIA 官方运行库清单（请检查网络连接后重试）：{ex.Message}", ex);
        }

        string tmpDir = Path.Combine(Path.GetTempPath(), "basalt-cuda-redist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            async Task DownloadAndExtract(string compKey)
            {
                var entry = await ParseRedistEntryAsync(manifestJson, compKey).ConfigureAwait(false);
                if (entry == null) throw new InvalidOperationException($"官方清单中未找到 {compKey} 的 Windows x64 包。");
                var url = RedistBaseUrl + entry.RelativePath;
                var zipPath = Path.Combine(tmpDir, Path.GetFileName(entry.RelativePath));

                onProgress?.Invoke($"开始下载官方运行库包 {compKey}（{entry.Version}）...");
                using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long? total = resp.Content.Headers.ContentLength;
                    await using var srcStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var dstStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    var buffer = new byte[1024 * 256];
                    long readTotal = 0;
                    int n;
                    DateTime lastReport = DateTime.MinValue;
                    while ((n = await srcStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                    {
                        await dstStream.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        readTotal += n;
                        if ((DateTime.UtcNow - lastReport).TotalMilliseconds > 600)
                        {
                            lastReport = DateTime.UtcNow;
                            var pct = total.HasValue && total.Value > 0 ? $" {readTotal * 100 / total.Value}%" : "";
                            onProgress?.Invoke($"正在下载 {compKey}：{readTotal / 1048576.0:F1} MB / {(total.HasValue ? $"{total.Value / 1048576.0:F0} MB" : "?")} ({pct.Trim()})");
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(entry.Sha256))
                {
                    onProgress?.Invoke("校验下载包 SHA-256...");
                    await using var verifyStream = File.OpenRead(zipPath);
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, ct).ConfigureAwait(false)).ToLowerInvariant();
                    if (!hash.Equals(entry.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"{compKey} 下载包 SHA-256 校验失败，已丢弃。");
                }

                onProgress?.Invoke("解压所需运行库到引擎目录...");
                var wantedNames = new HashSet<string>(stillMissing, StringComparer.OrdinalIgnoreCase);
                using var archive = ZipFile.OpenRead(zipPath);
                foreach (var e in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var fn = e.Name;
                    if (string.IsNullOrEmpty(fn) || !wantedNames.Contains(fn)) continue;
                    var dst = Path.Combine(targetBin, fn);
                    try
                    {
                        e.ExtractToFile(dst + ".new", true);
                        File.Move(dst + ".new", dst, true);
                    }
                    catch (IOException)
                    {
                        throw new InvalidOperationException($"写入 {fn} 失败：文件正被运行中的引擎占用，请先停止引擎后再点击「下载/修复运行库」。");
                    }
                }
            }

            if (needCudart)
                await DownloadAndExtract("cuda_cudart").ConfigureAwait(false);
            if (needCublas)
                await DownloadAndExtract("libcublas").ConfigureAwait(false);

            onProgress?.Invoke("运行库补齐完成。");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        return await CheckAsync(binDirOverride).ConfigureAwait(false);
    }
}
