using System.Threading;
using System.Windows;
using BasaltDesktop.Models;
using BasaltDesktop.Services;

namespace BasaltDesktop;

public partial class App : Application
{
    private static Mutex? _mutex;

    public static BasaltApi Api { get; private set; } = null!;
    public static BasaltServer Server { get; private set; } = null!;
    public static SettingsStore SettingsStore { get; private set; } = null!;
    public static AppSettings Settings => SettingsStore.Current;
    public static ConversationStore Convos { get; private set; } = null!;
    public static ModelDownloader Downloader { get; private set; } = null!;
    public static List<ConfigOption> Configs { get; private set; } = new();

    /// <summary>models 目录里已下载但还没有配置文件引用的模型（不是真实配置，供「引擎」页菜单自动创建配置用）。</summary>
    public static List<ConfigOption> UnconfiguredModels { get; private set; } = new();

    /// <summary>重新扫描 basalt_config*.json 与 models 目录里尚未配置的已下载模型。</summary>
    public static void ReloadConfigs()
    {
        Configs = AppPaths.DiscoverConfigs();
        UnconfiguredModels = AppPaths.DiscoverUnconfiguredModels(Configs);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, @"Local\BasaltDesktop_SingleInstance", out bool created);
        if (!created)
        {
            MessageBox.Show("Basalt 桌面已经在运行了。", "Basalt 桌面", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppPaths.DataDir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(AppPaths.DataDir, "error.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex.Exception}\r\n");
            }
            catch { }
            MessageBox.Show("发生了一个未处理的错误：\n" + ex.Exception.Message, "Basalt 桌面", MessageBoxButton.OK, MessageBoxImage.Warning);
            ex.Handled = true;
        };

        SettingsStore = new SettingsStore();
        SettingsStore.Load();
        ThemeManager.Initialize(SettingsStore.Current.ThemeId);
        Convos = new ConversationStore();
        Convos.Load();
        ReloadConfigs();

        var key = AppPaths.ReadApiKey();
        Api = new BasaltApi { ApiKey = key };
        Server = new BasaltServer(Api);
        Downloader = new ModelDownloader();

        var win = new MainWindow();
        MainWindow = win;
        win.Show();

        await Server.ProbeVersionAsync();
        win.NotifyVersionChanged();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            // 退出前暂停进行中的模型下载，等断点信息写入磁盘（下次打开可继续）
            Downloader?.PauseAllAndWait(4000);
        }
        catch { }
        try
        {
            if (Server != null && Server.OwnedRunning && Settings.StopServerOnExit)
            {
                Task.Run(() => Server.StopAsync()).Wait(16000);
            }
        }
        catch { }
        try { Server?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}


