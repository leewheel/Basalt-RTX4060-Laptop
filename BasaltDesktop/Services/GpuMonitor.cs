using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace BasaltDesktop.Services;

public sealed class GpuSample
{
    public bool Valid { get; set; }
    public string Name { get; set; } = "";
    public double Util { get; set; }
    public double MemUsedMiB { get; set; }
    public double MemTotalMiB { get; set; }
    public double TempC { get; set; }
    public double PowerW { get; set; }
    public double PowerLimitW { get; set; }
}

public sealed class RamSample
{
    public double TotalMiB { get; set; }
    public double UsedMiB { get; set; }
    public double Percent => TotalMiB > 0 ? UsedMiB / TotalMiB * 100 : 0;
}

public static class GpuMonitor
{
    private static string? _smiPath;
    private static bool _smiSearched;

    private static string? FindSmi()
    {
        if (_smiSearched) return _smiPath;
        _smiSearched = true;
        var candidates = new List<string>
        {
            "nvidia-smi.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe"),
            @"C:\Windows\System32\nvidia-smi.exe",
            @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe",
        };
        try
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var c = Path.Combine(dir.Trim(), "nvidia-smi.exe");
                if (File.Exists(c)) { _smiPath = c; return _smiPath; }
            }
        }
        catch { }
        foreach (var c in candidates.Skip(1))
        {
            if (File.Exists(c)) { _smiPath = c; return _smiPath; }
        }
        _smiPath = candidates[0];
        return _smiPath;
    }

    public static async Task<GpuSample?> QueryGpuAsync()
    {
        try
        {
            var smi = FindSmi();
            if (smi == null) return null;
            var psi = new ProcessStartInfo(smi)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw,power.limit");
            psi.ArgumentList.Add("--format=csv,noheader,nounits");
            using var p = Process.Start(psi);
            if (p == null) return null;
            var outputTask = p.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(4000);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch { try { p.Kill(); } catch { } return null; }
            var output = await outputTask.ConfigureAwait(false);
            var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(line)) return null;
            var parts = line.Split(',').Select(s => s.Trim()).ToArray();
            if (parts.Length < 7) return null;
            double P(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
            return new GpuSample
            {
                Valid = true,
                Name = parts[0],
                Util = P(parts[1]),
                MemUsedMiB = P(parts[2]),
                MemTotalMiB = P(parts[3]),
                TempC = P(parts[4]),
                PowerW = P(parts[5]),
                PowerLimitW = P(parts[6]),
            };
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static RamSample QueryRam()
    {
        try
        {
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref m))
            {
                double total = m.ullTotalPhys / 1048576.0;
                double avail = m.ullAvailPhys / 1048576.0;
                return new RamSample { TotalMiB = total, UsedMiB = total - avail };
            }
        }
        catch { }
        return new RamSample();
    }
}