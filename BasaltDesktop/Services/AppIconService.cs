using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace BasaltDesktop.Services;

/// <summary>
/// 固化任务栏 / 标题栏 / 窗口图标，避免单文件发布或重启后命中任务栏白框缓存：
/// 1) 进程级固定 AppUserModelID；2) 启动时把内嵌 app.ico 释放到 exe 同目录；
/// 3) 窗口 PropertyStore 显式写入 AppUserModel_ID 与 RelaunchIconResource；4) WM_SETICON 显式设置大小图标句柄。
/// </summary>
public static class AppIconService
{
    public const string FixedAppId = "leewheel.Basalt4060Laptop.v2";

    private static string? _icoPath;
    private static IntPtr _hBig, _hSmall;
    private static readonly object _lock = new();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IPropertyStore store);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant { public ushort vt; public ushort r1, r2, r3; public IntPtr p; public int p2; }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        uint GetCount(out uint c);
        uint GetAt(uint i, out PropertyKey k);
        uint GetValue(ref PropertyKey k, out PropVariant v);
        uint SetValue(ref PropertyKey k, ref PropVariant v);
        uint Commit();
    }

    private static readonly Guid PropertyStoreIid = new("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
    private static readonly Guid AppUserModelFmtid = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    /// <summary>进程启动时、创建任何窗口之前调用。</summary>
    public static string? Initialize()
    {
        try { SetCurrentProcessExplicitAppUserModelID(FixedAppId); } catch { }
        return EnsureIconFileExtracted();
    }

    public static string? EnsureIconFileExtracted()
    {
        lock (_lock)
        {
            try
            {
                if (_icoPath != null && File.Exists(_icoPath)) return _icoPath;
                string dst = Path.Combine(AppContext.BaseDirectory, "app.ico");
                var sri = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
                if (sri == null) return File.Exists(dst) ? dst : null;
                using var ms = new MemoryStream();
                sri.Stream.CopyTo(ms);
                byte[] data = ms.ToArray();
                bool write = true;
                if (File.Exists(dst))
                {
                    try { write = new FileInfo(dst).Length != data.Length; } catch { write = true; }
                }
                if (write)
                {
                    string tmp = dst + ".tmp";
                    File.WriteAllBytes(tmp, data);
                    File.Move(tmp, dst, true);
                }
                _icoPath = dst;
                return dst;
            }
            catch
            {
                return null;
            }
        }
    }

    public static void ApplyToWindow(Window win)
    {
        if (win == null) return;
        IntPtr hwnd = new WindowInteropHelper(win).Handle;
        if (hwnd == IntPtr.Zero) return;
        string? ico = EnsureIconFileExtracted();

        // 1. 清理窗口级 AppUserModel_ID / RelaunchIconResource：实测自定义 AppId 会让 Win11 任务栏忽略窗口 HICON 而回退默认窗口灰框图标
        try
        {
            Guid iid = PropertyStoreIid;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var ps) == 0 && ps != null)
            {
                ClearProp(ps, 26); // PKEY_AppUserModel_ID
                ClearProp(ps, 4);  // PKEY_AppUserModel_RelaunchIconResource
            }
        }
        catch { }

        // 2. 用 LoadImage 分别加载非空的 32x32 与 16x16 HICON 并发送 WM_SETICON（ExtractIconEx nIcons=1 时 small 句柄返回 NULL）
        if (!string.IsNullOrEmpty(ico))
        {
            try
            {
                IntPtr hBig, hSmall;
                lock (_lock)
                {
                    if (_hBig == IntPtr.Zero) _hBig = LoadImage(IntPtr.Zero, ico, 1, 32, 32, 0x0010);
                    if (_hSmall == IntPtr.Zero) _hSmall = LoadImage(IntPtr.Zero, ico, 1, 16, 16, 0x0010);
                    hBig = _hBig;
                    hSmall = _hSmall;
                }
                // 用 PostMessage 投递 WM_SETICON 到窗口消息队列（同线程 SendMessage 直达 WndProc 不会触发任务栏重绘）
                const uint WM_SETICON = 0x0080;
                if (hSmall != IntPtr.Zero) PostMessage(hwnd, WM_SETICON, new IntPtr(0), hSmall);
                if (hBig != IntPtr.Zero) PostMessage(hwnd, WM_SETICON, new IntPtr(1), hBig);
                // SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED = 0x0027
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0027);
            }
            catch { }
        }
    }

    private static void ClearProp(IPropertyStore ps, int pid)
    {
        var key = new PropertyKey { fmtid = AppUserModelFmtid, pid = pid };
        var pv = new PropVariant { vt = 0 }; // VT_EMPTY
        if (ps.SetValue(ref key, ref pv) == 0) ps.Commit();
    }

    private static void SetPropStr(IPropertyStore ps, int pid, string val)
    {
        IntPtr mem = IntPtr.Zero;
        try
        {
            var key = new PropertyKey { fmtid = AppUserModelFmtid, pid = pid };
            mem = Marshal.StringToCoTaskMemUni(val);
            var pv = new PropVariant { vt = 31, p = mem }; // VT_LPWSTR
            if (ps.SetValue(ref key, ref pv) == 0) ps.Commit();
        }
        finally
        {
            if (mem != IntPtr.Zero) Marshal.FreeCoTaskMem(mem);
        }
    }
}
