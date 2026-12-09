using Microsoft.UI.Xaml;
using System.IO;
using System.Threading;

namespace WpsMount.Wui
{
    public partial class App : Application
    {
        private Window? _window;

        public App()
        {
            UnhandledException += (s, e) =>
            {
                try
                {
                    File.AppendAllText(@"F:\WPS Colde Bridge\dist\wui-crash.log",
                        $"[{DateTime.Now:HH:mm:ss}] {e.Message}\n{e.Exception}\n\n");
                }
                catch { }
                e.Handled = true;
            };
            // InitializeComponent(); // TODO 二分排查：暂禁 XAML 资源初始化
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            // TODO 二分排查：暂不创建窗口
        }
    }
}
