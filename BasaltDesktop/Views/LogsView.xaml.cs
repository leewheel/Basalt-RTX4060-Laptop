using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BasaltDesktop.Services;

namespace BasaltDesktop.Views;

public partial class LogsView : UserControl
{
    private readonly object _gate = new();
    private readonly List<string> _lines = new();
    private const int MaxLines = 4000;
    private bool _subscribed;
    private bool _loadedOnce;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private string _lastExternalText = "";

    public LogsView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (!_subscribed)
            {
                _subscribed = true;
                App.Server.LogLine += OnLogLine;
                _timer.Tick += async (_, _) => { if (IsVisible) await PollExternalAsync(); };
                _timer.Start();
            }
            if (!_loadedOnce)
            {
                _loadedOnce = true;
                LoadSnapshot();
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _loadedOnce) { RebuildBox(); }
        };
    }

    private void LoadSnapshot()
    {
        lock (_gate)
        {
            _lines.Clear();
            _lines.AddRange(App.Server.SnapshotLogs());
        }
        RebuildBox();
    }

    private void RebuildBox()
    {
        string[] snap;
        lock (_gate) snap = _lines.ToArray();
        if (snap.Length == 0 && _lastExternalText.Length > 0)
        {
            // 外部引擎：本进程没有日志行，保留上次拉取到的远程日志
            LogBox.Text = _lastExternalText;
            if (AutoScroll.IsChecked == true) LogBox.ScrollToEnd();
            return;
        }
        LogBox.Text = snap.Length == 0 ? "" : string.Join("\n", snap) + "\n";
        LogBox.ScrollToEnd();
    }

    private void OnLogLine(string line)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            lock (_gate)
            {
                _lines.Add(line);
                if (_lines.Count > MaxLines) _lines.RemoveRange(0, _lines.Count - MaxLines);
            }
            var stamp = DateTime.Now.ToString("HH:mm:ss");
            LogBox.AppendText($"{stamp}  {line}\n");
            if (LogBox.Text.Length > 1_500_000)
            {
                RebuildBox();
                return;
            }
            if (AutoScroll.IsChecked == true) LogBox.ScrollToEnd();
        }));
    }

    private async Task PollExternalAsync()
    {
        if (App.Server.OwnedRunning) { SourceText.Text = "引擎进程输出（实时）"; return; }
        if (App.Server.State != EngineState.Ready) return;
        try
        {
            var logs = await App.Api.GetLogsAsync();
            if (!App.Server.OwnedRunning && App.Server.State == EngineState.Ready)
            {
                SourceText.Text = "远程日志（外部引擎 /api/logs）";
            }
            if (logs.Count == 0) return;
            var sb = new StringBuilder();
            foreach (var l in logs.TakeLast(300))
            {
                var t = l.Time > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(l.Time * 1000)).ToLocalTime().ToString("HH:mm:ss") : "--:--:--";
                sb.Append(t).Append("  ");
                if (!string.IsNullOrEmpty(l.Lvl)) sb.Append('[').Append(l.Lvl).Append("] ");
                sb.AppendLine(l.Msg);
            }
            var text = sb.ToString();
            // 内容未变且文本框里仍有内容时跳过；页面重新显示时 RebuildBox 会清空 LogBox，此时需要重新写入
            if (text == _lastExternalText && LogBox.Text.Length > 0) return;
            _lastExternalText = text;
            // 仅在没有本地进程日志时展示远程日志
            lock (_gate) { if (_lines.Count > 0) return; }
            LogBox.Text = text;
            if (AutoScroll.IsChecked == true) LogBox.ScrollToEnd();
        }
        catch { /* ignore */ }
    }

    private void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrEmpty(LogBox.Text)) Clipboard.SetText(LogBox.Text);
        }
        catch { }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        lock (_gate) _lines.Clear();
        LogBox.Clear();
        App.Server.ClearLogs();
        _lastExternalText = "";
    }

    private void OpenEngineLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = null;
            lock (_gate)
            {
                foreach (var line in _lines)
                {
                    var idx = line.IndexOf("engine log:", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        path = line[(idx + "engine log:".Length)..].Trim();
                        break;
                    }
                }
            }
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }
            var dir = Path.Combine(AppPaths.RootDir, "logs");
            if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false });
            else
            {
                var exeDir = Path.GetDirectoryName(AppPaths.ExePath) ?? AppPaths.RootDir;
                if (Directory.Exists(exeDir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{exeDir}\"") { UseShellExecute = false });
            }
        }
        catch { }
    }
}