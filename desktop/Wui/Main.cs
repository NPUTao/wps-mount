using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System;
using System.Threading;

namespace WpsMount.Wui
{
    /// <summary>自定义入口（DISABLE_XAML_GENERATED_MAIN）：单实例保护 + autostart 参数。</summary>
    internal static class Program
    {
        internal static Mutex? SingleMutex;
        internal static EventWaitHandle? ShowSignal;

        [STAThread]
        private static int Main(string[] args)
        {
            // 临时排障日志（部署验证通过后清理）
            var log = @"F:\WPS Colde Bridge\dist\wui-crash.log";
            void Trace(string m) { try { System.IO.File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss.fff}] {m}\n"); } catch { } }

            Trace("[Main] 进程启动 args=" + string.Join(",", args));
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var arg = (args.FirstOrDefault() ?? "").ToLowerInvariant();
            if (arg == "autostart") App.AutoStartMode = true;

            Trace("[Main] mutex 前");
            SingleMutex = new Mutex(true, "WpsMount-Wui-SingleInstance", out var first);
            if (!first)
            {
                Trace("[Main] 已有实例，唤醒后退出");
                try { EventWaitHandle.OpenExisting("WpsMount-ShowMain").Set(); } catch { }
                return 0;
            }
            ShowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "WpsMount-ShowMain");
            Trace("[Main] mutex ok");

            global::WinRT.ComWrappersSupport.InitializeComWrappers();
            Trace("[Main] comwrappers ok");

            Application.Start(p =>
            {
                Trace("[App.Start] 进入");
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
                Trace("[App.Start] App 构造完成");
            });
            Trace("[Main] App.Start 返回（应用已退出）");
            return 0;
        }
    }
}

namespace WpsMount.Wui
{
    public partial class App
    {
        /// <summary>开机自启标志（autostart 参数）：启动完成后自动挂载全部盘。</summary>
        public static bool AutoStartMode;
    }
}
