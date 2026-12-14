using Microsoft.UI.Xaml;
using System;
using System.IO;

namespace WpsMount.Wui
{
    public partial class App : Application
    {
    private Window? _window;
    /// <summary>主窗口引用（设置页退出按钮 / 托盘等需要跨页面操作窗口）。</summary>
    public static Window? MainWindow;

    /// <summary>排障日志：写到可写目录（失败再退 %TEMP%），不再硬编码盘符。</summary>
    public static void TraceLog(string m)
    {
        var dir = Path.GetTempPath();
        try { dir = WpsMount.Paths.DataDir; } catch { }
        try { File.AppendAllText(Path.Combine(dir, "wui-crash.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {m}\n"); } catch { }
    }

    public App()
    {
        UnhandledException += (s, e) =>
        {
            var dir = Path.GetTempPath();
            try { dir = WpsMount.Paths.DataDir; } catch { }
            try
            {
                File.AppendAllText(Path.Combine(dir, "wui-crash.log"),
                    $"[{DateTime.Now:HH:mm:ss}] {e.Message}\n{e.Exception}\n\n");
            }
            catch { }
            e.Handled = true;
        };
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            if (Autostart.RepairIfStale())
                TraceLog("[自启] 已迁移旧 VBS 自启为快捷方式（去除 wscript 间接层）");
        }
        catch { }
        TraceLog("[OnLaunched] 开始创建主窗口");
        _window = new MainWindow();
        MainWindow = _window;
        var shown = false;
        _window.Activated += (s, _) =>
        {
            if (!shown) { shown = true; TraceLog("[OnLaunched] 窗口已激活显示"); }
        };
        _window.Activate();
        TraceLog("[OnLaunched] Activate 已调用");
    }
    }
}
