using H.NotifyIcon;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Threading.Tasks;

namespace WpsMount.Wui
{
    public sealed partial class MainWindow : Window
    {
        private TaskbarIcon? _tray;
        private bool _exiting;          // 托盘“退出”已请求
        private bool _forceClose;

        public MainWindow()
        {
            InitializeComponent();
            Title = "WPS 网盘挂载";
            AppWindow.Title = "WPS 网盘挂载";

            // 窗口尺寸与居中（WinUI 3 的 Window 无 Width/Height 属性）
            var wa = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);
            var size = new Windows.Graphics.SizeInt32(1000, 700);
            AppWindow.Resize(size);
            AppWindow.Move(new Windows.Graphics.PointInt32(
                wa.WorkArea.X + Math.Max(0, (wa.WorkArea.Width - size.Width) / 2),
                wa.WorkArea.Y + Math.Max(0, (wa.WorkArea.Height - size.Height) / 2)));

            ContentFrame.Navigate(typeof(Pages.HomePage));

            // 单实例唤醒：另一个实例启动时弹出本窗口
            new Task(() =>
            {
                while (true)
                {
                    try { Program.ShowSignal?.WaitOne(); } catch { return; }
                    DispatcherQueue.TryEnqueue(() => { AppWindow.Show(); Activate(); });
                }
            }).Start();

            InitTray();

            // 关闭行为：按配置——最小化到托盘（首次弹提示）或直接退出；托盘菜单“退出”= 等待上传后退出
            AppWindow.Closing += (s, e) =>
            {
                if (_forceClose) { _tray?.Dispose(); return; }
                if (!_exiting)
                {
                    if (Backend.Config.CloseAction == "exit") { _exiting = true; Close(); return; }
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
                if (Backend.Server == null && Backend.Queue == null && Backend.Mounts.Count == 0) { _tray?.Dispose(); return; }
                e.Cancel = true;
                Backend.AppendLog("正在等待剩余上传完成后退出……（托盘菜单再点一次“退出”可强制退出）");
                _ = Task.Run(async () =>
                {
                    try { if (Backend.Queue != null) await Backend.Queue.StopAsync(TimeSpan.FromSeconds(120)); } catch { }
                    foreach (var m in Backend.Mounts)
                    {
                        try { await m.Queue.StopAsync(TimeSpan.FromSeconds(120)); } catch { }
                        try { m.Host.Dispose(); } catch { }
                    }
                    try { Backend.Server?.Stop(); } catch { }
                    DispatcherQueue.TryEnqueue(() => { _forceClose = true; Backend.Server = null; Backend.Mounts.Clear(); _tray?.Dispose(); Close(); });
                });
            };

            _ = RunOnBootAsync();
            App.TraceLog("[MainWindow] 构造完成（XAML/导航/托盘）");
        }

        /// <summary>开机自启：启动完成后自动挂载全部盘（失败重试 3 次——开机网络可能未就绪）。</summary>
        private async Task RunOnBootAsync()
        {
            if (!App.AutoStartMode) return;
            try
            {
                await Task.Delay(1000);
                if (string.IsNullOrWhiteSpace(Backend.Config.Cookie)) return;
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    if (Backend.AnyDriveMounted()) return;
                    Backend.AppendLog($"开机自启：正在自动挂载（第 {attempt}/3 次）……");
                    await Backend.RunMountAsync();
                    if (Backend.AnyDriveMounted()) return;
                    if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(5));
                }
                Backend.AppendLog("开机自启：自动挂载未成功，可稍后在主页手动点【一键挂载】。");
            }
            catch (Exception ex) { Backend.AppendLog("开机自启挂载失败：" + ex.Message); }
        }

        private void HideToTray()
        {
            AppWindow.Hide();
            Backend.TrimMemory();
            Backend.AppendLog("已最小化到托盘后台常驻（单击托盘图标恢复；右键菜单可退出）");
        }

        /// <summary>从托盘恢复主窗口。</summary>
        private void ShowMain()
        {
            AppWindow.Show();
            Activate();
        }

        /// <summary>托盘图标：单击恢复主窗口；右键菜单（显示主窗口 / 退出程序）。</summary>
        private void InitTray()
        {
            try
            {
                _tray = new TaskbarIcon
                {
                    ToolTipText = "WPS 网盘挂载",
                    // XAML 右键菜单必须用 SecondWindow 模式（默认 PopupMenu 不渲染 MenuFlyout）
                    ContextMenuMode = ContextMenuMode.SecondWindow,
                };
                // 托盘图标：WinUI 层用 IconSource（BitmapImage），Core 层用 Icon——双保险
                try
                {
                    var icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "tray.ico");
                    if (System.IO.File.Exists(icoPath))
                    {
                        _tray.Icon = new System.Drawing.Icon(icoPath);
                        _tray.IconSource = new BitmapImage(new Uri("file:///" + icoPath.Replace('\\', '/')));
                    }
                }
                catch { }
                _tray.ForceCreate();
                // 左键单击 → 恢复主窗口（从托盘唤回）。WinUI 版无 Click 事件，用 Command 模式
                _tray.NoLeftClickDelay = true; // 立即响应单击（不等双击判定窗口）
                _tray.LeftClickCommand = new SimpleCommand(() => DispatcherQueue.TryEnqueue(ShowMain));

                var flyout = new MenuFlyout();
                var show = new MenuFlyoutItem { Text = "显示主窗口" };
                show.Click += (_, _) => ShowMain();
                var exit = new MenuFlyoutItem { Text = "退出程序" };
                exit.Click += (_, _) =>
                {
                    if (_exiting) { _forceClose = true; _tray?.Dispose(); Close(); return; }
                    _exiting = true;
                    Close(); // 走 Closing 的“等待上传完成”分支
                };
                flyout.Items.Add(show);
                flyout.Items.Add(new MenuFlyoutSeparator());
                flyout.Items.Add(exit);
                _tray.ContextFlyout = flyout;
            }
            catch (Exception ex)
            {
                Backend.AppendLog("托盘初始化失败：" + ex.Message);
            }
        }

        /// <summary>导航：侧栏选择 → 切换页面。</summary>
        public void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItem is not NavigationViewItem item) return;
            var tag = item.Tag?.ToString();
            var page = tag switch
            {
                "mounts" => typeof(Pages.MountsPage),
                "settings" => typeof(Pages.SettingsPage),
                "log" => typeof(Pages.LogPage),
                _ => typeof(Pages.HomePage),
            };
            if (ContentFrame.Content?.GetType() != page)
                ContentFrame.Navigate(page);
        }

    }
}

/// <summary>极简 ICommand（托盘 LeftClickCommand 需要）。</summary>
internal sealed class SimpleCommand : System.Windows.Input.ICommand
{
    private readonly Action _exec;
    public SimpleCommand(Action exec) => _exec = exec;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => _exec();
}
