using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Linq;

namespace WpsMount.Wui.Pages
{
    /// <summary>主页：登录 / WebDAV 服务 / 一键挂载 / 断开，状态实时显示。</summary>
    public sealed partial class HomePage : Page
    {
        private bool _busy;

        public HomePage()
        {
            InitializeComponent();
            Loaded += (_, _) => RefreshUi();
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
            TService.Text = Backend.Server != null ? "服务状态  🟢 运行中  " + cfg.Url : "服务状态  ⚪ 已停止";

            var mounted = Backend.Mounts.Select(m => m.Drive).Distinct().ToList();
            var plan = Backend.MountPlan();
            TMount.Text = "挂载状态  " + (mounted.Count > 0
                ? $"🟢 已挂载 {string.Join(" ", mounted.Select(d => d + "✅"))}"
                : $"⚪ {string.Join("/", plan.Select(p => p.Drive).Distinct())} 未挂载");
            TRoot.Text = "挂载清单：" + string.Join("；", plan.Select(p =>
                (p.Label.Length > 0 ? p.Label + "：" : "") + p.Root + " → " + p.Drive));

            BtnMount.Content = $"💻 一键挂载（{string.Join(" ", plan.Select(p => p.Drive).Distinct())}）";
            BtnUnmount.Content = "🔌 断开全部盘";
            SetBusy(_busy);
        }

        public async void BtnLogin_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            Backend.AppendLog("点击【登录】：开始登录流程……");
            SetBusy(true);
            await Backend.RunLoginAsync();
            RefreshUi();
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
