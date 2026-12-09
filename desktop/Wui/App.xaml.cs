using Microsoft.UI.Xaml;
using System;
using System.IO;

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
            InitializeComponent();
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            _window = new MainWindow();
            _window.Activate();
        }
    }
}
