using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WpsMount;

namespace WpsMount.Wui.Pages
{
    /// <summary>主页：登录 / WebDAV 服务 / 一键挂载 / 断开，状态实时显示。</summary>
    public sealed partial class HomePage : Page
    {
        private bool _busy;
        private readonly DispatcherQueueTimer _timer;   // 状态轮询：开机自启后台挂载完成后 UI 自动同步

        public HomePage()
        {
            InitializeComponent();
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(2);
            _timer.Tick += (_, _) => RefreshUi();
            Loaded += (_, _) => { RefreshUi(); _timer.Start(); };
            Unloaded += (_, _) => _timer.Stop();
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            BtnLogin.IsEnabled = !busy;
            BtnMount.IsEnabled = !busy;
            BtnUnmount.IsEnabled = !busy;
            BtnStart.IsEnabled = !busy && Backend.Server == null;
            BtnStop.IsEnabled = Backend.Server != null;
        }

        private void RefreshUi()
        {
            var cfg = Backend.Config;
            var hasLogin = !string.IsNullOrWhiteSpace(cfg.Cookie);
            LoginBanner.IsOpen = !hasLogin;
            TLogin.Text = hasLogin ? "登录状态  ✅ 已登录" : "登录状态  ❌ 未登录";
            // 网络盘（WebDAV）模式才需要启动服务；本地磁盘（WinFsp）模式无需服务
            var needWebDav = cfg.FsMode == "webdav" || (cfg.FsMode != "winfsp" && !WinFspMount.Installed());
            TService.Text = Backend.Server != null
                ? "服务状态  🟢 运行中  " + cfg.Url
                : needWebDav ? "服务状态  ⚪ 已停止" : "服务状态  ⚪ 未启动（本地磁盘模式无需服务）";

            // 已挂载 = 本进程持有的盘 ∪ 系统中真实存在的计划盘符（覆盖持久网络映射等外部挂载）
            var plan = Backend.MountPlan();
            var mounted = Backend.Mounts.Select(m => m.Drive).Distinct().ToList();
            foreach (var d in plan.Select(p => p.Drive).Distinct())
                if (!mounted.Contains(d) && DrivePresent(d)) mounted.Add(d);

            TMount.Text = "挂载状态  " + (mounted.Count > 0
                ? $"🟢 已挂载 {string.Join(" ", mounted.Select(d => d + "✅"))}"
                : $"⚪ {string.Join("/", plan.Select(p => p.Drive).Distinct())} 未挂载");
            TRoot.Text = "挂载清单：" + string.Join("；", plan.Select(p =>
                (p.Label.Length > 0 ? p.Label + "：" : "") + p.Root + " → " + p.Drive));

            BtnMount.Content = $"💻 一键挂载（{string.Join(" ", plan.Select(p => p.Drive).Distinct())}）";
            BtnUnmount.Content = "🔌 断开全部盘";
            SetBusy(_busy);
        }

        /// <summary>盘符当前是否在系统中真实存在（含持久网络映射、其他实例挂载的盘）。</summary>
        private static bool DrivePresent(string drive)
        {
            try { return Directory.Exists(drive.EndsWith(':') ? drive + "\\" : drive); }
            catch { return false; }
        }

        public async void BtnLogin_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            Backend.AppendLog("点击【登录】：开始登录流程……");
            SetBusy(true);
            var r = await Backend.RunLoginAsync();
            RefreshUi();
            SetBusy(false);
            await ShowLoginResultDialogAsync(r);
        }

        /// <summary>登录结果弹窗：成功/失败都在主页给可见反馈，不再只进【运行日志】页。</summary>
        private async Task ShowLoginResultDialogAsync(LoginResult r)
        {
            try
            {
                var dlg = new ContentDialog
                {
                    Title = r.Ok ? "✅ 登录成功" : "❌ 登录未完成",
                    Content = r.Ok
                        ? "Cookie 已保存，可以【一键挂载】了。"
                        : (string.IsNullOrWhiteSpace(r.Message) ? "原因未知，请到【运行日志】页查看详情。" : r.Message),
                    CloseButtonText = "知道了",
                    XamlRoot = (App.MainWindow?.Content as FrameworkElement)?.XamlRoot,
                };
                await dlg.ShowAsync();
            }
            catch { }
        }

        public void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            Backend.StartServer();
            RefreshUi();
        }

        public async void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            SetBusy(true);
            await Backend.StopServerAsync();
            RefreshUi();
        }

        public async void BtnMount_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            SetBusy(true);
            await Backend.RunMountAsync();
            RefreshUi();
        }

        public void BtnUnmount_Click(object sender, RoutedEventArgs e)
        {
            Backend.RunUnmountAll();
            RefreshUi();
        }
    }
}
