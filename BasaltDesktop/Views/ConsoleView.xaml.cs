using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BasaltDesktop.Services;
using Microsoft.Web.WebView2.Core;

namespace BasaltDesktop.Views;

public partial class ConsoleView : UserControl
{
    private bool _initStarted;
    private bool _webReady;
    private bool _navigated;
    private string _injectedKey = "";
    private bool _bootScriptAdded;

    public ConsoleView()
    {
        InitializeComponent();
        ThemeManager.Changed += OnThemeChanged;
        Loaded += async (_, _) => await EnsureInitAsync();
    }

    private void OnThemeChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (_webReady) Web.DefaultBackgroundColor = ToDrawing(ThemeManager.Current.Bg);
            }
            catch { }
            if (_webReady && _navigated) _ = ApplyWebThemeAsync();
        }));
    }

    private static System.Drawing.Color ToDrawing(string hex)
    {
        var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)!;
        return System.Drawing.Color.FromArgb(c.A, c.R, c.G, c.B);
    }

    private async Task ApplyWebThemeAsync()
    {
        if (!_webReady) return;
        try
        {
            var lit = JsonSerializer.Serialize(ThemeManager.BuildWebCss());
            var js =
                "(function(){try{" +
                "localStorage.setItem('basalt.hostThemeCss'," + lit + ");" +
                "var s=document.getElementById('basalt-host-theme');" +
                "if(!s){s=document.createElement('style');s.id='basalt-host-theme';(document.head||document.documentElement).appendChild(s);}" +
                "s.textContent=" + lit + ";" +
                "}catch(e){}})();";
            await Web.CoreWebView2.ExecuteScriptAsync(js);
        }
        catch { /* ignore */ }
    }

    private async Task EnsureInitAsync()
    {
        if (_initStarted) return;
        _initStarted = true;
        RefreshServerUi();
        try
        {
            Directory.CreateDirectory(AppPaths.WebViewDir);
            var env = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDir);
            await Web.EnsureCoreWebView2Async(env);
            var core = Web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                try { Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true }); } catch { }
            };
            Web.NavigationCompleted += Web_NavigationCompleted;
            _webReady = true;
            try { Web.DefaultBackgroundColor = ToDrawing(ThemeManager.Current.Bg); } catch { }
            InjectKey();
            RefreshServerUi();
        }
        catch (Exception ex)
        {
            Overlay.Visibility = Visibility.Visible;
            OverlayStartBtn.Visibility = Visibility.Collapsed;
            OverlayText.Text = "无法初始化内置浏览器（WebView2）：" + ex.Message + "\n可点击右上角「在浏览器中打开」使用网页控制台。";
        }
    }

    private void InjectKey()
    {
        if (!_webReady) return;
        try
        {
            var key = AppPaths.ReadApiKey();
            if (!_bootScriptAdded)
            {
                var keyLit = JsonSerializer.Serialize(key);
                var script =
                    "(function(){try{" +
                    "localStorage.setItem('basalt-theme','dark');" +
                    "if(" + keyLit + ".length){sessionStorage.setItem('basalt.key'," + keyLit + ");}" +
                    "if(!localStorage.getItem('basalt.lang')){localStorage.setItem('basalt.lang','zh');}" +
                    "}catch(e){}})();";
                _ = Web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(script);
                _bootScriptAdded = true;
            }
            if (key != _injectedKey)
            {
                _injectedKey = key;
                if (key.Length > 0)
                {
                    var keyLit2 = JsonSerializer.Serialize(key);
                    _ = Web.CoreWebView2.ExecuteScriptAsync("(function(){try{sessionStorage.setItem('basalt.key'," + keyLit2 + ");}catch(e){}})();");
                }
            }
        }
        catch { /* ignore */ }
    }

    private void NavigateHome()
    {
        if (!_webReady) return;
        try
        {
            InjectKey();
            _navigated = true;
            UrlText.Text = App.Api.BaseUrl + "/";
            Web.CoreWebView2.Navigate(App.Api.BaseUrl + "/");
        }
        catch { /* ignore */ }
    }

    public void RefreshServerUi()
    {
        if (!IsLoaded && !_initStarted) return;
        bool ready = App.Server.State == EngineState.Ready;
        if (ready)
        {
            Overlay.Visibility = Visibility.Collapsed;
            if (_webReady && !_navigated) NavigateHome();
        }
        else
        {
            Overlay.Visibility = Visibility.Visible;
            OverlayStartBtn.Visibility = App.Server.State is EngineState.Stopped or EngineState.Error ? Visibility.Visible : Visibility.Collapsed;
            OverlayText.Text = App.Server.State switch
            {
                EngineState.Starting or EngineState.Loading => string.IsNullOrEmpty(App.Server.StatusDetail) ? "引擎正在启动，加载完成后会自动打开页面…" : App.Server.StatusDetail,
                EngineState.Stopping => "正在停止引擎…",
                EngineState.Error => "引擎异常：" + App.Server.StatusDetail,
                _ => "引擎尚未启动。启动后这里会加载 Basalt 内置的 Web 控制台（聊天 / 基准测试 / 配置编辑 / 运行统计）。",
            };
        }
    }

    private void OverlayStart_Click(object sender, RoutedEventArgs e)
    {
        var cfg = App.Configs.FirstOrDefault(c => c.FileName == App.Settings.ConfigFile) ?? App.Configs.FirstOrDefault();
        if (cfg != null) _ = App.Server.StartAsync(cfg);
    }

    private async void Web_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        try
        {
            UrlText.Text = Web.CoreWebView2.Source;
            BackBtn.IsEnabled = Web.CoreWebView2.CanGoBack;
            ForwardBtn.IsEnabled = Web.CoreWebView2.CanGoForward;
        }
        catch { }
        // 每次页面加载完成后把宿主的六套主题配色注入 Web 控制台（并隐藏网页自带的浅色/深色按钮）
        await ApplyWebThemeAsync();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        try { if (_webReady && Web.CoreWebView2.CanGoBack) Web.CoreWebView2.GoBack(); } catch { }
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        try { if (_webReady && Web.CoreWebView2.CanGoForward) Web.CoreWebView2.GoForward(); } catch { }
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_webReady) return;
            if (!_navigated) { if (App.Server.State == EngineState.Ready) NavigateHome(); }
            else Web.CoreWebView2.Reload();
        }
        catch { }
    }

    private void OpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(App.Api.BaseUrl + "/") { UseShellExecute = true }); } catch { }
    }
}