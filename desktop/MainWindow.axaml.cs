using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace WpsMount;

public partial class MainWindow : Window
{
    private AppConfig _cfg;
    private WebDavServer? _server;
    private IWpsClient? _client;
    private DavTree? _treeP;      // WebDAV 服务用树
    private UploadQueue? _queueP; // WebDAV 服务用上传队列
    /// <summary>已挂载的本地盘（host + 实际盘符 + 各自的上传队列）</summary>
    private readonly List<(Fsp.FileSystemHost Host, string Drive, UploadQueue Queue)> _mounts = new();
    private bool _busy, _suppressFsMode;
    private bool _suppressLang;
    private bool _forceClose;
    private bool _suppressAuto;
    private bool _exiting;          // 托盘“退出”已请求（等待上传中）
    private bool _closePrompting;   // 关闭提示框展示中（防重入）
    private TrayIcon? _tray;        // 托盘常驻
    private DispatcherTimer? _trimTimer; // 托盘期间工作集修剪（仅隐藏时跑）
    private EventWaitHandle? _showSignal; // 二次启动唤醒信号

    // 侧栏导航
    private Button _navHome = null!, _navMounts = null!, _navSettings = null!, _navLog = null!;
    private Grid _pageHome = null!, _pageMounts = null!, _pageSettings = null!, _pageLog = null!;

    // 主页
    private Border _banner = null!;
    private TextBlock _tLogin = null!, _tService = null!, _tMount = null!, _tRoot = null!;
    private Button _btnLogin = null!, _btnStart = null!, _btnStop = null!, _btnMount = null!, _btnUnmount = null!;

    // 设置页
    private Button _btnPassword = null!, _btnFolder = null!, _btnCheck = null!, _btnExit = null!, _btnSpeed = null!, _btnUpdate = null!, _btnUpdateAll = null!, _btnProbe = null!, _btnWikiProbe = null!, _btnBehavior = null!;
    private TextBox _numUp = null!, _numDown = null!, _numStall = null!, _numDelete = null!, _numCache = null!;
    private ListBox _lbDeps = null!;
    private ComboBox _cmbFsMode = null!, _cmbLang = null!, _cmbCloseAction = null!;
    private CheckBox _chkAuto = null!, _chkAutoStart = null!;
    private Button _btnCacheClean = null!, _btnCacheDir = null!;
    private TextBlock _txtCacheTmp = null!, _txtCacheRec = null!;
    private TextBox _txtCacheDir = null!;

    // 挂载管理页
    private Button _btnMountsSave = null!,
        _btnTreeRefresh = null!, _btnTreeNew = null!, _btnTreeMount = null!;
    private StackPanel _mountRows = null!;
    private Canvas _mountOverlay = null!;
    private TextBlock _txtTreeSel = null!;
    private TreeView _treeMounts = null!;

    /// <summary>目录树节点（挂载管理页左侧）：Path 为可直接用作挂载根的完整 spec。</summary>
    private sealed class MountTreeNode
    {
        public string Name { get; set; } = "";
        /// <summary>挂载 spec：组名 或 组名/子目录/…（可直接填入挂载清单）</summary>
        public string Path { get; set; } = "";
        public long GroupId { get; set; }
        public long FolderId { get; set; }   // 0 = 组根
        public bool Loaded { get; set; }    // 子级是否已加载（懒加载）
        public System.Collections.ObjectModel.ObservableCollection<MountTreeNode> Children { get; } = new();
    }

    // 日志页
    private TextBox _log = null!;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        _cfg = AppConfig.Load(Paths.ConfigFile, create: true);
        Lang.Apply(_cfg.Language); // 界面语言（XAML DynamicResource 即时刷新）
        FindControls();
        HookEvents();
        _numUp.Text = _cfg.UploadSpeedMB > 0 ? _cfg.UploadSpeedMB.ToString("0.##") : "0";
        _numDown.Text = _cfg.DownloadSpeedMB > 0 ? _cfg.DownloadSpeedMB.ToString("0.##") : "0";
        _numStall.Text = _cfg.DownloadStallSec.ToString();
        _numDelete.Text = _cfg.DeleteTimeoutSec.ToString();
        _numCache.Text = _cfg.CacheTtl.ToString();
        _txtCacheDir.Text = _cfg.CacheDir;
        BuildMountRows();
        SpeedLimits.Upload.Limit = (long)(_cfg.UploadSpeedMB * 1048576);
        SpeedLimits.Download.Limit = (long)(_cfg.DownloadSpeedMB * 1048576);
        // 日志跨会话追加（不再覆盖）：开机自启的失败记录不会被下一次启动抹掉，便于排查
        try { System.IO.File.AppendAllText(Paths.LogFile, $"[{DateTime.Now:HH:mm:ss}] ===== 会话开始 ====={Environment.NewLine}"); } catch { }
        InitTray();
        InitLogFlush(); // 日志批处理：400ms 聚合刷 UI（大量上传/下载时不打爆 UI 线程）
        if (Autostart.RepairIfStale()) // 启动自愈：旧版坏自启脚本（开机 800A0401 弹窗）或 exe 路径变化时自动重写
            AppendLog("检测到旧版开机自启脚本已损坏（开机报「语句未结束」），已自动修复");
        AppendLog("WPS 网盘挂载已启动");
        AppendLog("提示：主页点【登录 / 重新登录】，在弹出的浏览器里完成登录。");
        if (Program.AutoStartMode) _ = AutoMountOnBoot(); // 开机自启：启动完成后自动挂载
        RefreshUi();
        if (string.IsNullOrWhiteSpace(_cfg.Cookie))
        {
            AppendLog("检测到尚未登录，即将自动打开浏览器……");
            _ = RunLoginAsync(true);
        }
    }

    private void FindControls()
    {
        _navHome = Find<Button>("navHome");
        _navMounts = Find<Button>("navMounts");
        _navSettings = Find<Button>("navSettings");
        _navLog = Find<Button>("navLog");
        _pageHome = Find<Grid>("pageHome");
        _pageMounts = Find<Grid>("pageMounts");
        _pageSettings = Find<Grid>("pageSettings");
        _pageLog = Find<Grid>("pageLog");
        _banner = Find<Border>("banner");
        _tLogin = Find<TextBlock>("txtLogin");
        _tService = Find<TextBlock>("txtService");
        _tMount = Find<TextBlock>("txtMount");
        _tRoot = Find<TextBlock>("txtRoot");
        _btnLogin = Find<Button>("btnLogin");
        _btnStart = Find<Button>("btnStart");
        _btnStop = Find<Button>("btnStop");
        _btnMount = Find<Button>("btnMount");
        _btnUnmount = Find<Button>("btnUnmount");
        _btnPassword = Find<Button>("btnPassword");
        _btnFolder = Find<Button>("btnFolder");
        _btnCheck = Find<Button>("btnCheck");
        _btnProbe = Find<Button>("btnProbe");
        _btnWikiProbe = Find<Button>("btnWikiProbe");
        _btnExit = Find<Button>("btnExit");
        _btnSpeed = Find<Button>("btnSpeed");
        _btnUpdate = Find<Button>("btnUpdate");
        _btnUpdateAll = Find<Button>("btnUpdateAll");
        _numUp = Find<TextBox>("numUp");
        _numDown = Find<TextBox>("numDown");
        _lbDeps = Find<ListBox>("lbDeps");
        _cmbFsMode = Find<ComboBox>("cmbFsMode");
        _cmbLang = Find<ComboBox>("cmbLang");
        _cmbCloseAction = Find<ComboBox>("cmbCloseAction");
        _numStall = Find<TextBox>("numStall");
        _numDelete = Find<TextBox>("numDelete");
        _numCache = Find<TextBox>("numCache");
        _btnBehavior = Find<Button>("btnBehavior");
        _btnMountsSave = Find<Button>("btnMountsSave");
        _btnTreeRefresh = Find<Button>("btnTreeRefresh");
        _btnTreeNew = Find<Button>("btnTreeNew");
        _btnTreeMount = Find<Button>("btnTreeMount");
        _mountRows = Find<StackPanel>("mountRows");
        _txtTreeSel = Find<TextBlock>("txtTreeSel");
        _treeMounts = Find<TreeView>("treeMounts");
        _chkAuto = Find<CheckBox>("chkAuto");
        _chkAutoStart = Find<CheckBox>("chkAutoStart");
        _btnCacheClean = Find<Button>("btnCacheClean");
        _btnCacheDir = Find<Button>("btnCacheDir");
        _txtCacheDir = Find<TextBox>("txtCacheDir");
        _txtCacheTmp = Find<TextBlock>("txtCacheTmp");
        _txtCacheRec = Find<TextBlock>("txtCacheRec");
        _mountOverlay = Find<Canvas>("mountOverlay");
        _log = Find<TextBox>("logBox");
    }

    private T Find<T>(string name) where T : Control =>
        this.FindControl<T>(name) ?? throw new InvalidOperationException("缺少控件 " + name);

    private void HookEvents()
    {
        _navHome.Click += (_, _) => ShowPage(0);
        _navMounts.Click += (_, _) => ShowPage(1);
        _navSettings.Click += (_, _) => ShowPage(2);
        _navLog.Click += (_, _) => ShowPage(3);

        _btnLogin.Click += (_, _) => _ = RunLoginAsync(false);
        _btnStart.Click += (_, _) => StartServer();
        _btnStop.Click += (_, _) => _ = StopServerAsync();
        _btnMount.Click += (_, _) => _ = RunMountAsync();
        _btnUnmount.Click += (_, _) => RunUnmount();
        _btnPassword.Click += (_, _) => _ = RunSetPasswordAsync();
        _btnFolder.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = "\"" + Paths.BaseDir + "\"" }); } catch { } };
        _btnCheck.Click += (_, _) => _ = RunCheckAsync();
        _btnProbe.Click += (_, _) => _ = RunProbeAsync();
        _btnWikiProbe.Click += (_, _) => _ = RunWikiProbeAsync();
        _btnExit.Click += (_, _) => Close();
        _btnUpdate.Click += (_, _) => _ = RunUpdateCheckAsync();
        _btnUpdateAll.Click += (_, _) => _ = RunUpdateAllAsync();

        _btnSpeed.Click += (_, _) =>
        {
            var up = ParseSpeed(_numUp.Text);
            var down = ParseSpeed(_numDown.Text);
            try
            {
                ConfigStore.SaveSpeeds(Paths.ConfigFile, up, down);
                ReloadConfig();
                SpeedLimits.Upload.Limit = (long)(up * 1048576);
                SpeedLimits.Download.Limit = (long)(down * 1048576);
                AppendLog(up <= 0 && down <= 0
                    ? "✅ 已保存：上行/下行均不限速（跑满带宽）"
                    : $"✅ 已保存限速：上行 {FormatSpeed(up)}、下行 {FormatSpeed(down)}（立即生效）");
            }
            catch (Exception ex) { AppendLog("❌ 保存限速失败：" + ex.Message); }
        };

        _suppressFsMode = true;
        _cmbFsMode.ItemsSource = new List<string> { Lang.T("自动（推荐）", "Auto (recommended)"), Lang.T("本地磁盘（WinFsp）", "Local disk (WinFsp)"), Lang.T("网络盘（WebDAV）", "Network drive (WebDAV)") };
        _cmbFsMode.SelectedIndex = _cfg.FsMode switch { "winfsp" => 1, "webdav" => 2, _ => 0 };
        _suppressFsMode = false;
        _cmbFsMode.SelectionChanged += (_, _) =>
        {
            if (_suppressFsMode) return;
            var mode = _cmbFsMode.SelectedIndex switch { 1 => "winfsp", 2 => "webdav", _ => "auto" };
            var label = _cmbFsMode.SelectedIndex switch { 1 => "本地磁盘（WinFsp）", 2 => "网络盘（WebDAV）", _ => "自动" };
            try { ConfigStore.SaveFsMode(Paths.ConfigFile, mode); } catch (Exception ex) { AppendLog("❌ 保存失败：" + ex.Message); }
            ReloadConfig();
            AppendLog("✅ 挂载模式已设为：" + label + "（下次挂载生效）");
        };

        _suppressLang = true;
        _cmbLang.ItemsSource = new List<string> { "中文", "English" };
        _cmbLang.SelectedIndex = _cfg.Language == "en" ? 1 : 0;
        _cmbCloseAction.ItemsSource = new List<string> { Lang.T("最小化到托盘（推荐）", "Minimize to tray (recommended)"), Lang.T("直接退出", "Exit directly") };
        _cmbCloseAction.SelectedIndex = _cfg.CloseAction == "exit" ? 1 : 0;
        _suppressLang = false;
        _cmbCloseAction.SelectionChanged += (_, _) =>
        {
            if (_suppressLang) return;
            var act = _cmbCloseAction.SelectedIndex == 1 ? "exit" : "tray";
            try { ConfigStore.SaveCloseAction(Paths.ConfigFile, act); } catch (Exception ex) { AppendLog("❌ 保存失败：" + ex.Message); }
            ReloadConfig();
            AppendLog(act == "exit"
                ? "✅ 关闭按钮已设为：直接退出"
                : "✅ 关闭按钮已设为：最小化到托盘");
        };
        _cmbLang.SelectionChanged += (_, _) =>
        {
            if (_suppressLang) return;
            var code = _cmbLang.SelectedIndex == 1 ? "en" : "zh";
            try { ConfigStore.SaveLanguage(Paths.ConfigFile, code); } catch (Exception ex) { AppendLog("❌ 保存语言失败：" + ex.Message); }
            ReloadConfig();
            Lang.Apply(code);
            // 下拉选项与托盘菜单跟随语言
            var fsIdx = _cmbFsMode.SelectedIndex;
            _suppressFsMode = true;
            _cmbFsMode.ItemsSource = new List<string> { Lang.T("自动（推荐）", "Auto (recommended)"), Lang.T("本地磁盘（WinFsp）", "Local disk (WinFsp)"), Lang.T("网络盘（WebDAV）", "Network drive (WebDAV)") };
            _cmbFsMode.SelectedIndex = fsIdx;
            _suppressFsMode = false;
            var caIdx = _cmbCloseAction.SelectedIndex;
            _cmbCloseAction.ItemsSource = new List<string> { Lang.T("最小化到托盘（推荐）", "Minimize to tray (recommended)"), Lang.T("直接退出", "Exit directly") };
            _cmbCloseAction.SelectedIndex = caIdx;
            if (_tray != null) _tray.Menu = BuildTrayMenu();
            RefreshUi();
        };

        _btnBehavior.Click += (_, _) =>
        {
            var stall = (int)ParseSpeed(_numStall.Text); if (stall <= 0) stall = 30;
            var del = (int)ParseSpeed(_numDelete.Text); if (del <= 0) del = 300;
            var cache = (int)ParseSpeed(_numCache.Text); if (cache < 0) cache = 0;
            try
            {
                ConfigStore.SaveBehavior(Paths.ConfigFile, cache, stall, del);
                ReloadConfig();
                AppendLog($"✅ 已保存防卡死/缓存参数：下载停滞 {stall}s、删除超时 {del}s、目录缓存 {cache}s（重启应用后生效）");
            }
            catch (Exception ex) { AppendLog("❌ 保存失败：" + ex.Message); }
        };

        _btnMountsSave.Click += (_, _) => SaveMountRows();
        _btnCacheClean.Click += (_, _) => CleanCacheNow();
        _btnCacheDir.Click += (_, _) =>
        {
            var dir = (_txtCacheDir.Text ?? "").Trim();
            try
            {
                if (dir.Length > 0) Directory.CreateDirectory(dir); // 笔误当场暴露
                ConfigStore.SaveCacheDir(Paths.ConfigFile, dir);
                ReloadConfig();
                AppendLog(dir.Length == 0
                    ? "✅ 缓存放目录已恢复为系统临时目录（重启应用后生效）"
                    : "✅ 缓存放目录已保存：" + dir + "（重启应用后生效）");
                UpdateCacheStats();
            }
            catch (Exception ex) { AppendLog("❌ 保存失败：" + ex.Message); }
        };
        _btnTreeRefresh.Click += (_, _) => _ = RefreshMountTreeAsync();
        _btnTreeNew.Click += (_, _) => _ = NewTreeFolderAsync();
        _btnTreeMount.Click += (_, _) =>
        {
            if (_treeMounts.SelectedItem is not MountTreeNode n || n.Path.Length == 0)
            { AppendLog("请先在左侧目录树中选中一个目录"); return; }
            var row = AddMountRow(n.Name, n.Path, NextFreeDrive());
            _txtTreeSel.Text = "已加入清单：" + n.Path + "（记得点【保存挂载清单】）";
            // 选中目录像水一样从中间按钮“流”到右侧新行：等布局完成再起飞
            Dispatcher.UIThread.Post(() => FlyChip(n.Name, _btnTreeMount, row), DispatcherPriority.Render);
        };
        _treeMounts.SelectionChanged += (_, _) =>
        {
            if (_treeMounts.SelectedItem is MountTreeNode n)
            {
                _txtTreeSel.Text = "已选中：" + n.Path;
                _ = LoadTreeNodeChildrenAsync(n); // 选中即拉取子级：点一下就能展开下一层
            }
        };
        // 展开事件（冒泡路由）：点 ▶ 展开任意层级时拉取该节点的子目录
        _treeMounts.AddHandler(TreeViewItem.ExpandedEvent, (_, e) =>
        {
            if (e.Source is TreeViewItem item && item.DataContext is MountTreeNode n)
                _ = LoadTreeNodeChildrenAsync(n);
        }, Avalonia.Interactivity.RoutingStrategies.Bubble);

        _chkAuto.Click += (_, _) =>
        {
            if (_suppressAuto) return;
            try
            {
                if (_chkAuto.IsChecked == true) { Autostart.Install(); AppendLog("✅ 已开启开机自启"); }
                else { Autostart.Uninstall(); AppendLog("✅ 已关闭开机自启"); }
            }
            catch (Exception ex) { AppendLog("❌ 开机自启设置失败：" + ex.Message); }
            RefreshUi();
        };

        // 关窗（✕）：按设置走——tray=最小化到托盘（首次弹提示），exit=直接退出；
        // 托盘菜单“退出”→ 等后台剩余上传完成后真正退出（等待中再点一次 = 强制退出）
        Closing += (_, e) =>
        {
            if (_forceClose) { _tray?.Dispose(); return; }
            if (!_exiting)
            {
                e.Cancel = true;
                if (_cfg.CloseAction == "exit") { _exiting = true; Close(); return; }
                if (_cfg.CloseHintShown) { HideToTray(); return; }
                _ = PromptCloseAsync(); // 首次点 ✕：弹提示让用户选（选完记住，之后按设置走）
                return;
            }
            if (_server == null && _queueP == null && _mounts.Count == 0) { _tray?.Dispose(); return; }
            e.Cancel = true;
            AppendLog("正在等待剩余上传完成后退出……（托盘菜单再点一次“退出”可强制退出）");
            ShowPage(3);
            var server = _server;
            var qp = _queueP;
            var mounts = _mounts.ToList();
            _ = Task.Run(async () =>
            {
                try { if (qp != null) await qp.StopAsync(TimeSpan.FromSeconds(120)); } catch { }
                foreach (var m in mounts)
                {
                    try { await m.Queue.StopAsync(TimeSpan.FromSeconds(120)); } catch { }
                    try { m.Host.Dispose(); } catch { }
                }
                try { server?.Stop(); } catch { }
                Dispatcher.UIThread.Post(() => { _forceClose = true; _server = null; _mounts.Clear(); _tray?.Dispose(); Close(); });
            });
        };
    }

    /// <summary>隐藏到托盘常驻（修剪一次工作集 + 启动托盘期间低频修剪）。</summary>
    private void HideToTray()
    {
        Hide();
        TrimMemory();
        _trimTimer?.Start();
        AppendLog("已最小化到托盘后台常驻（单击托盘图标恢复；右键菜单可退出）");
    }

    /// <summary>首次点 ✕ 的提示框：最小化到托盘（默认）或直接退出；选择后记住不再弹。</summary>
    private async Task PromptCloseAsync()
    {
        if (_closePrompting) return;
        _closePrompting = true;
        try
        {
            var tcs = new TaskCompletionSource<bool>();
            var trayBtn = new Button { Content = Lang.T("最小化到托盘", "Minimize to tray"), Classes = { "primary" } };
            var exitBtn = new Button { Content = Lang.T("直接退出", "Exit now") };
            var w = new Window
            {
                Title = Lang.T("关闭窗口", "Close window"), Width = 460, Height = 210,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false, ShowInTaskbar = false,
                Content = new StackPanel
                {
                    Margin = new Avalonia.Thickness(16), Spacing = 12,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = Lang.T(
                                "程序将最小化到系统托盘继续运行（挂载不中断）。\n图标在任务栏右下角“^”折叠区，单击可恢复窗口。\n以后点 ✕ 直接按此行为执行；可在【设置 → 关闭按钮行为】改为直接退出。",
                                "The app will keep running in the system tray (mounts stay active).\nClick the tray icon (behind the “^” arrow) to restore.\nThis will be the default ✕ behavior from now on; change it in Settings."),
                            TextWrapping = TextWrapping.Wrap, FontSize = 13,
                        },
                        new StackPanel
                        {
                            Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                            Children = { trayBtn, exitBtn }
                        }
                    }
                }
            };
            trayBtn.Click += (_, _) => { tcs.TrySetResult(true); w.Close(); };
            exitBtn.Click += (_, _) => { tcs.TrySetResult(false); w.Close(); };
            w.Closed += (_, _) => tcs.TrySetResult(true);
            await w.ShowDialog(this);
            var toTray = await tcs.Task;
            try { ConfigStore.SaveCloseHintShown(Paths.ConfigFile, true); } catch { }
            ReloadConfig();
            if (toTray) HideToTray();
            else { _exiting = true; Close(); }
        }
        finally { _closePrompting = false; }
    }

    private static double ParseSpeed(string? text)
    {
        return double.TryParse((text ?? "").Trim(), System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0
            ? v : 0;
    }

    private static string FormatSpeed(double mbps) => mbps <= 0 ? "不限速" : mbps.ToString("0.##") + " MB/s";

    private void ShowPage(int index)
    {
        _pageHome.IsVisible = index == 0;
        _pageMounts.IsVisible = index == 1;
        _pageSettings.IsVisible = index == 2;
        _pageLog.IsVisible = index == 3;
        _navHome.Background = index == 0 ? B(Color.FromRgb(0xDF, 0xEC, 0xFB)) : null;
        _navMounts.Background = index == 1 ? B(Color.FromRgb(0xDF, 0xEC, 0xFB)) : null;
        _navSettings.Background = index == 2 ? B(Color.FromRgb(0xDF, 0xEC, 0xFB)) : null;
        _navLog.Background = index == 3 ? B(Color.FromRgb(0xDF, 0xEC, 0xFB)) : null;
        // 页面切换淡入（官方 Animation API）
        var page = index switch { 0 => (Visual)_pageHome, 1 => _pageMounts, 2 => _pageSettings, _ => _pageLog };
        var anim = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(180),
            Children =
            {
                new KeyFrame { KeyTime = TimeSpan.Zero, Setters = { new Setter(Visual.OpacityProperty, 0.0) } },
                new KeyFrame { KeyTime = TimeSpan.FromMilliseconds(180), Setters = { new Setter(Visual.OpacityProperty, 1.0) } }
            }
        };
        _ = anim.RunAsync(page);
        if (index == 2) UpdateCacheStats(); // 设置页：缓存数值常驻右侧，进入即刷新
    }

    private static Brush B(Color c) => new SolidColorBrush(c);

    private IWpsClient BuildClient() =>
        new WpsClient(_cfg.Cookie, _cfg.UserAgent, _cfg.Mode, _cfg.CompanyId, _cfg.HttpTimeout);

    private void ReloadConfig() => _cfg = AppConfig.Load(Paths.ConfigFile, create: true);

    /// <summary>确保后端组件（WPS 客户端 / WebDAV 服务树与队列）就绪。</summary>
    private void EnsureBackend()
    {
        if (_client != null && _treeP != null && _queueP != null) return;
        // 清理历史会话遗留的上传暂存孤儿（应用崩溃/被杀时来不及删除的 wpsmount-*.tmp）：
        // pending 条目只存在于内存，重启后这些 tmp 无人引用也无人删除，会永久占盘。
        // 只清上传暂存（>24h），不动 wpsmount-recycle（那是回收站内容，属用户数据）。
        try
        {
            var freed = 0L; var n = 0;
            foreach (var f in Directory.EnumerateFiles(_cfg.CacheRoot, "wpsmount-*.tmp"))
            {
                try
                {
                    if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalHours > 24)
                    {
                        freed += new System.IO.FileInfo(f).Length;
                        File.Delete(f); n++;
                    }
                }
                catch { }
            }
            if (n > 0) AppendLog($"🧹 已清理 {n} 个历史遗留的上传暂存，释放 {freed / 1024.0 / 1024.0:F0} MB");
        }
        catch { }
        _client = BuildClient();
        // WebDAV 服务树：尊重配置的 root_group（留空 = personal 聚合）
        _treeP = new DavTree(_client, _cfg.CacheTtl, string.IsNullOrWhiteSpace(_cfg.RootGroup) ? "personal" : _cfg.RootGroup);
        _queueP = new UploadQueue(_client, _treeP, s => AppendLog(s), deleteTimeoutSec: _cfg.DeleteTimeoutSec);
    }

    /// <summary>当前挂载计划（挂载清单为空时回退为默认双盘：个人空间用具体组——聚合虚拟根不可写，
    /// 新建文件会被 Windows 弹“需要权限”；团队文档保持聚合便于浏览全部群）。</summary>
    private List<(string Label, string Root, string Drive)> MountPlan()
    {
        var plan = _cfg.MountList();
        if (plan.Count == 0)
            plan = new List<(string, string, string)>
            {
                ("个人空间", "我的企业文档", _cfg.Drive),
                ("团队文档", "team", _cfg.DriveTeam),
            };
        return plan;
    }

    private bool AnyDriveMounted()
    {
        try { return _mounts.Count > 0 || MountPlan().Any(p => Directory.Exists(p.Drive + "\\")); }
        catch { return false; }
    }

    private void RefreshUi()
    {
        var hasLogin = !string.IsNullOrWhiteSpace(_cfg.Cookie);
        _banner.IsVisible = !hasLogin;
        _tLogin.Text = hasLogin ? Lang.T("登录状态  ✅ 已登录", "Login  ✅ Logged in") : Lang.T("登录状态  ❌ 未登录", "Login  ❌ Not logged in");
        _tService.Text = _server != null ? Lang.T("服务状态  🟢 运行中  ", "Service  🟢 Running  ") + _cfg.Url : Lang.T("服务状态  ⚪ 已停止", "Service  ⚪ Stopped");
        var mounted = _mounts.Select(m => m.Drive).Distinct().ToList();
        var plan = MountPlan();
        _tMount.Text = Lang.T("挂载状态  ", "Mounts  ") + (mounted.Count > 0
            ? $"🟢 {Lang.T("已挂载", "mounted")} {string.Join(" ", mounted.Select(d => d + "✅"))}"
            : $"⚪ {string.Join("/", plan.Select(p => p.Drive).Distinct())} {Lang.T("未挂载", "not mounted")}");
        _tRoot.Text = Lang.T("挂载清单：", "Mount plan: ") + string.Join("；", plan.Select(p =>
            (p.Label.Length > 0 ? p.Label + "：" : "") + p.Root + " → " + p.Drive));

        _btnMount.Content = $"{Lang.T("💻 一键挂载（", "💻 Mount all (")}{string.Join(" ", plan.Select(p => p.Drive).Distinct())}）";
        _btnUnmount.Content = Lang.T("🔌 断开全部盘", "🔌 Unmount all");

        _btnLogin.IsEnabled = !_busy;
        _btnStart.IsEnabled = hasLogin && _server == null && !_busy;
        _btnStop.IsEnabled = _server != null;
        _btnMount.IsEnabled = hasLogin && !_busy;
        _btnUnmount.IsEnabled = !_busy;
        _btnPassword.IsEnabled = !_busy;
        _btnCheck.IsEnabled = hasLogin && !_busy;
        _btnProbe.IsEnabled = hasLogin && !_busy;
        _btnWikiProbe.IsEnabled = hasLogin && !_busy;
        _btnUpdate.IsEnabled = !_busy;

        _suppressAuto = true;
        _chkAuto.IsChecked = Autostart.IsInstalled;
        _suppressAuto = false;
    }

    // 日志批处理：大量上传/下载时每秒可达 50+ 行，逐行 Text += 在 UI 线程是 O(n²) 拼接
    // （曾把 UI 线程打满导致应用卡死）。改为后台线程写文件 + 400ms 批量刷 UI。
    private readonly object _logGate = new();
    private readonly System.Text.StringBuilder _logBuf = new System.Text.StringBuilder();
    private DispatcherTimer? _flushTick;

    public void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        try { System.IO.File.AppendAllText(Paths.LogFile, line + Environment.NewLine); } catch { }
        lock (_logGate)
        {
            _logBuf.AppendLine(line);
            if (_logBuf.Length > 65536) _logBuf.Remove(0, _logBuf.Length / 2); // 缓冲防膨胀
        }
    }

    private void InitLogFlush()
    {
        // 常驻低频定时器（空缓冲时直接返回，开销可忽略）；AppendLog 可能来自后台线程，
        // 不能在那里触碰 DispatcherTimer，故不在 AppendLog 里 Start。
        _flushTick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _flushTick.Tick += (_, _) =>
        {
            string chunk;
            lock (_logGate)
            {
                if (_logBuf.Length == 0) return;
                chunk = _logBuf.ToString();
                _logBuf.Clear();
            }
            _log.Text += chunk;
            // UI 日志框超过 ~256KB 时砍掉前半（完整日志仍在 log.txt 里）
            if (_log.Text.Length > 262144)
                _log.Text = "……（已裁剪早期日志，完整内容见 log.txt）……" + Environment.NewLine +
                            _log.Text[(_log.Text.Length / 2)..];
            _log.CaretIndex = _log.Text?.Length ?? 0;
        };
        _flushTick.Start();
    }

    // ---------------- 内存优化 & 托盘常驻 ----------------

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    /// <summary>修剪进程工作集：先强制 GC 压缩托管堆，再把不活跃内存页换出（双管齐下）。</summary>
    private static void TrimMemory()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
        }
        catch { }
    }

    /// <summary>程序化生成托盘图标（32×32：蓝底白色磁盘），不依赖外部文件。</summary>
    private static WindowIcon CreateTrayIcon()
    {
        using var surface = SkiaSharp.SKSurface.Create(
            new SkiaSharp.SKImageInfo(32, 32, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul));
        var c = surface.Canvas;
        c.Clear(SkiaSharp.SKColors.Transparent);
        using (var bg = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0x00, 0x78, 0xD4), IsAntialias = true })
            c.DrawRoundRect(new SkiaSharp.SKRoundRect(new SkiaSharp.SKRect(1, 1, 31, 31), 8), bg);
        using (var w = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.White, IsAntialias = true })
        {
            c.DrawRoundRect(new SkiaSharp.SKRoundRect(new SkiaSharp.SKRect(7, 11, 25, 21), 2), w); // 盘体
            c.DrawCircle(10.5f, 16, 1.8f, w);                                                     // 指示灯
            c.DrawRoundRect(new SkiaSharp.SKRoundRect(new SkiaSharp.SKRect(13, 15, 22, 17), 1), w); // 读写槽
        }
        using var img = surface.Snapshot();
        using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return new WindowIcon(data.AsStream());
    }

    /// <summary>构建托盘右键菜单（语言切换时重建以刷新文案）。</summary>
    private NativeMenu BuildTrayMenu()
    {
        var showItem = new NativeMenuItem { Header = Lang.T("显示主窗口", "Show main window") };
        var exitItem = new NativeMenuItem { Header = Lang.T("退出程序", "Exit") };
        showItem.Click += (_, _) => ShowMain();
        exitItem.Click += (_, _) =>
        {
            if (_exiting) { _forceClose = true; _tray?.Dispose(); Close(); return; } // 等待上传中再点 = 强制退出
            _exiting = true;
            Close(); // 走 Closing 的“等待上传完成”分支
        };
        var menu = new NativeMenu();
        menu.Add(showItem);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(exitItem);
        return menu;
    }

    private void InitTray()
    {
        _tray = new TrayIcon
        {
            Icon = CreateTrayIcon(),
            ToolTipText = "WPS 网盘挂载",
            Menu = BuildTrayMenu(),
            IsVisible = true,
        };
        // 关键：必须注册到 Application 的 TrayIcon.Icons，平台层才会真正创建托盘图标
        // （直接 new TrayIcon 不挂 Icons，Windows 上不会显示——之前图标“消失”的原因）
        TrayIcon.SetIcons(Avalonia.Application.Current!, new TrayIcons { _tray });
        _tray.Clicked += (_, _) => ShowMain();
        // 启动峰值清理：初始化完成 30 秒后修剪一次（JIT 代码/临时对象占的启动峰值）
        var once = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        once.Tick += (_, _) => { once.Stop(); TrimMemory(); };
        once.Start();
        // 工作集修剪：只在窗口隐藏（托盘常驻）时低频执行——
        // 窗口可见/正在读写时修剪会把热内存页换出，反而造成卡顿。
        _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        _trimTimer.Tick += (_, _) => { if (!IsVisible) TrimMemory(); };
        // 二次启动信号：另一个实例启动时唤醒本实例显示主窗口
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "WpsMount-ShowMain");
        _ = Task.Run(() =>
        {
            while (true)
            {
                try { _showSignal.WaitOne(); } catch { return; }
                Dispatcher.UIThread.Post(ShowMain);
            }
        });
    }

    /// <summary>从托盘恢复主窗口。</summary>
    private void ShowMain()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _trimTimer?.Stop(); // 可见期间不修剪
    }

    private void StartServer()
    {
        if (_server != null) { AppendLog("服务已在运行：" + _cfg.Url); return; }
        if (string.IsNullOrWhiteSpace(_cfg.Cookie)) { AppendLog("❌ 尚未登录，请先登录"); return; }
        try
        {
            EnsureBackend();
            var server = new WebDavServer(_cfg, _client!, _treeP!, _queueP);
            server.OnError = s => AppendLog("⚠ 服务端：" + s);
            server.Start();
            _server = server;
            AppendLog("✅ 服务已启动：" + _cfg.Url);
            AppendLog("   点击【一键挂载双盘】即可在资源管理器里使用。");
        }
        catch (Exception ex)
        {
            _server = null;
            if (ex.Message.Contains("conflicts with an existing registration"))
                AppendLog("❌ 服务启动失败：端口 8705 被旧程序残留占用。请重启电脑（或用任务管理器结束旧的 WpsMount.exe）后重试。WinFsp 本地磁盘挂载不受影响。");
            else
                AppendLog("❌ 服务启动失败：" + ex.Message);
        }
        RefreshUi();
    }

    private async Task StopServerAsync(bool flush = true)
    {
        if (_server == null) return;
        // 本地磁盘挂载不依赖 WebDAV 服务：停止服务不影响挂载
        if (_mounts.Count > 0)
        {
            try { _server?.Stop(); } catch { }
            _server = null;
            AppendLog("WebDAV 服务已停止（本地磁盘挂载保持运行）");
            RefreshUi();
            return;
        }
        if (flush && _queueP != null)
        {
            AppendLog("等待剩余上传完成（挂载盘已可见，正在同步到云端）……");
            var pending = await _queueP.StopAsync(TimeSpan.FromSeconds(120));
            try { _server?.Stop(); } catch { }
            _server = null;
            _client = null; _treeP = null; _queueP = null; // 队列已停，下次使用时重建
            AppendLog(pending > 0
                ? $"⚠ 服务已停止，仍有 {pending / 1024.0 / 1024.0:F1} MB 未同步完成（下次启动服务请重新复制这些文件）"
                : "✅ 服务已停止，所有上传已同步到云端");
        }
        else
        {
            try { _server?.Stop(); } catch { }
            _server = null;
            AppendLog("服务已停止");
        }
        RefreshUi();
    }

    private async Task RunLoginAsync(bool firstRun)
    {
        if (_busy) return;
        _busy = true; RefreshUi();
        AppendLog(firstRun ? "首次使用：打开浏览器登录 WPS……" : "正在打开浏览器登录 WPS……");
        ShowPage(3);
        try
        {
            var r = await LoginWizard.RunAsync(_cfg.Mode, log: s => AppendLog("  " + s));
            if (r.Ok)
            {
                ConfigStore.SaveAuth(Paths.ConfigFile, r.Cookie, r.UserAgent, r.CompanyId);
                ReloadConfig();
                AppendLog($"✅ 登录成功！企业ID={r.CompanyId}");
                if (_chkAutoStart.IsChecked == true) { AppendLog("自动启动服务……"); StartServer(); }
                else AppendLog("请点击【▶ 启动服务】");
            }
            else AppendLog((firstRun ? "❌ 登录未完成：" : "❌ 登录失败：") + r.Message);
        }
        catch (Exception ex) { AppendLog("❌ 登录异常：" + ex.Message); }
        finally { _busy = false; RefreshUi(); }
    }

    private async Task RunLogoutAsync()
    {
        await StopServerAsync();
        ConfigStore.SaveAuth(Paths.ConfigFile, "", null, 0);
        ReloadConfig();
        AppendLog("✅ 已退出登录（清除本机凭证）");
        RefreshUi();
    }

    /// <summary>挂载指定盘符；被占用时自动尝试相邻空闲盘符（最多 4 个）。</summary>
    private (Fsp.FileSystemHost?, string) MountWithFallback(
        AppConfig cfg, IWpsClient client, DavTree tree, UploadQueue queue, string drive, string label = "")
    {
        var log = new Action<string>(s => AppendLog("  " + s));
        var host = WinFspMount.TryMount(cfg, client, tree, queue, drive, log, out var err, label);
        if (host != null) return (host, drive);
        AppendLog("⚠ " + drive + " 挂载失败：" + err + "，尝试相邻盘符……");
        if (drive.Length == 0) return (null, drive);
        var letter = drive[0];
        for (var i = 1; i <= 4; i++)
        {
            var alt = (char)(letter - i) + ":";
            if (alt[0] < 'D') break;
            if (Directory.Exists(alt + "\\")) continue;
            var h = WinFspMount.TryMount(cfg, client, tree, queue, alt, log, out _, label);
            if (h != null)
            {
                AppendLog($"✅ {drive} 被占用，已自动改挂 {alt}");
                return (h, alt);
            }
        }
        return (null, drive);
    }

    /// <summary>开机自启流程：等网络就绪 + 自动挂载（失败自动重试 3 次——开机后 WiFi/DNS
    /// 经常尚未就绪，首次挂载的组列表 API 会失败，之前因此 Z: 未挂载、点标签弹“位置不可用”）。</summary>
    private async Task AutoMountOnBoot()
    {
        try
        {
            await Task.Delay(1000); // 尽早挂载：Explorer 会恢复上次打开的盘标签，挂载越早完成弹“位置不可用”的窗口越小
            if (string.IsNullOrWhiteSpace(_cfg.Cookie)) { AppendLog("开机自启：尚未登录，跳过自动挂载"); return; }
            if (_chkAutoStart.IsChecked == true && _server == null) StartServer();
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                if (AnyDriveMounted()) return;
                AppendLog($"开机自启：正在自动挂载（第 {attempt}/3 次）……");
                await RunMountAsync();
                if (AnyDriveMounted()) { return; }
                if (attempt < 3)
                {
                    AppendLog("挂载未成功（开机后网络可能尚未就绪），5 秒后重试……");
                    await Task.Delay(TimeSpan.FromSeconds(5));
                }
            }
            AppendLog("开机自启：自动挂载未成功，可稍后在主页手动点【一键挂载】。");
        }
        catch (Exception ex) { AppendLog("开机自启挂载失败：" + ex.Message); }
    }

    private async Task RunMountAsync()
    {
        ShowPage(3);
        var plan = MountPlan();
        AppendLog($"正在挂载 {plan.Count} 个盘……");
        if (AnyDriveMounted()) { AppendLog("盘已挂载（如需重挂请先断开）"); RefreshUi(); return; }
        if (string.IsNullOrWhiteSpace(_cfg.Cookie)) { AppendLog("❌ 尚未登录，请先登录"); return; }

        var mode = _cfg.FsMode;
        if (mode == "auto" && WinFspMount.Installed()) mode = "winfsp";
        if (mode == "winfsp")
        {
            // RaiDrive 残留检测：它会占用盘符并显示网络图标
            try
            {
                if (Process.GetProcessesByName("RaiDrive.Mount.Service.x64").Length > 0 ||
                    Process.GetProcessesByName("RaiDrive").Length > 0 ||
                    Process.GetProcessesByName("RaiDrive.Mount.Service").Length > 0)
                    AppendLog("⚠ 检测到 RaiDrive 仍在运行：它会占用盘符并显示网络图标。请在 RaiDrive 中删除连接（或卸载）后断开重挂。");
            }
            catch { }
            // 清理残留的网络盘符映射（net use 持久映射会遮住 WinFsp 卷）
            try
            {
                foreach (var d in plan.Select(p => p.Drive).Distinct())
                {
                    var (okD, _) = MountHelper.UnmountDrive(d);
                    if (okD) AppendLog("🧹 已清理 " + d + " 的残留网络映射");
                }
            }
            catch { }
            EnsureBackend();
            // 按挂载清单逐盘挂载：每盘独立目录树与上传队列（根可为组名或 组名/子目录）；
            // 盘符被占（如 RaiDrive 残留映射）时自动尝试相邻盘符
            var okAny = false;
            foreach (var (label, root, drive) in plan)
            {
                var tree = new DavTree(_client!, _cfg.CacheTtl, root);
                var queue = new UploadQueue(_client!, tree, s => AppendLog(s), deleteTimeoutSec: _cfg.DeleteTimeoutSec);
                var (h, actual) = MountWithFallback(_cfg, _client!, tree, queue, drive, label);
                if (h != null)
                {
                    _mounts.Add((h, actual, queue));
                    okAny = true;
                    AppendLog($"✅ 已挂载为本地磁盘 {actual}（{root}{(label.Length > 0 ? " · " + label : "")}）");
                }
                else AppendLog($"⚠ 挂载失败（{root}，所有候选盘符均不可用）");
            }

            if (okAny)
            {
                try { Process.Start("explorer.exe"); } catch { }
                RefreshUi();
                return;
            }
            if (_cfg.FsMode == "winfsp") { RefreshUi(); return; }
            AppendLog("自动回退为网络盘模式（WebDAV 映射，仅个人盘）……");
        }

        if (_server == null) { AppendLog("❌ 请先【▶ 启动服务】再挂载"); return; }

        // 1) 普通权限直接尝试（映射驱动器本身不需要管理员）
        var (ok, msg) = MountHelper.MountDrive(_cfg, _cfg.Drive);
        if (ok)
        {
            AppendLog("✅ " + msg);
            try { Process.Start("explorer.exe"); } catch { }
            RefreshUi();
            return;
        }
        AppendLog("❌ " + msg);

        // 2) 非管理员 → UAC 提权重试，并把结果回传日志
        if (!MountHelper.IsAdmin())
        {
            AppendLog("尝试以管理员权限重试挂载（请在 UAC 弹窗中点【是】）……");
            var exe = Environment.ProcessPath;
            if (exe == null) { AppendLog("❌ 无法定位程序。"); return; }
            var resultFile = Path.Combine(Paths.BaseDir, "mount-result.txt");
            try { if (File.Exists(resultFile)) File.Delete(resultFile); } catch { }
            try
            {
                Process.Start(new ProcessStartInfo(exe) { Arguments = "mount", UseShellExecute = true, Verb = "runas" });
            }
            catch (Exception ex)
            {
                AppendLog("❌ 无法启动提权窗口（可能取消了 UAC）：" + ex.Message);
                return;
            }

            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(600);
                if (File.Exists(resultFile))
                {
                    try
                    {
                        var text = File.ReadAllText(resultFile).Trim();
                        AppendLog((text.StartsWith("OK", StringComparison.OrdinalIgnoreCase) ? "✅ " : "❌ ") + text);
                        if (text.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
                        {
                            try { Process.Start("explorer.exe"); } catch { }
                        }
                    }
                    catch { }
                    RefreshUi();
                    return;
                }
                if (_server == null) return;
            }
            AppendLog("⏰ 等待提权挂载结果超时（可能取消了 UAC）。");
        }
        RefreshUi();
    }

    private void RunUnmount()
    {
        if (_mounts.Count > 0)
        {
            var allOk = true;
            foreach (var m in _mounts.ToList())
            {
                try { m.Host.Dispose(); }
                catch (Exception ex) { allOk = false; AppendLog($"❌ 断开 {m.Drive} 失败：" + ex.Message); }
            }
            _mounts.Clear();
            if (allOk) AppendLog("✅ 已断开全部本地磁盘");
            RefreshUi();
            return;
        }
        foreach (var d in MountPlan().Select(p => p.Drive).Distinct())
        {
            var (ok, msg) = MountHelper.UnmountDrive(d);
            AppendLog((ok ? "✅ " : "❌ ") + msg);
        }
        RefreshUi();
    }

    // ---------------- 挂载管理页 ----------------

    /// <summary>按配置的挂载清单构建行（空清单时展示默认双盘供参考）</summary>
    private void BuildMountRows()
    {
        _mountRows.Children.Clear();
        foreach (var (label, root, drive) in _cfg.MountList()) AddMountRow(label, root, drive);
        if (_mountRows.Children.Count == 0)
        {
            AddMountRow("个人空间", "我的企业文档", _cfg.Drive);
            AddMountRow("团队文档", "team", _cfg.DriveTeam);
        }
    }

    /// <summary>添加挂载行：名称（=挂载后的卷标，可编辑）| 只读目录（由左侧目录树决定）| 盘符。</summary>
    private Grid AddMountRow(string label, string root, string drive)
    {
        var tbName = new TextBox { Text = label, PlaceholderText = "名称（挂载后即卷标）" };
        var tbRoot = new TextBox
        {
            Text = root, IsReadOnly = true, Opacity = 0.75,
            Margin = new Thickness(8, 0, 0, 0), PlaceholderText = "（目录树所选）"
        };
        var combo = new ComboBox { Width = 80, Margin = new Thickness(8, 0, 0, 0) };
        var drives = new List<string>();
        for (var c = 'D'; c <= 'Z'; c++) drives.Add(c + ":");
        combo.ItemsSource = drives;
        combo.SelectedIndex = Math.Max(0, drives.IndexOf(drive));
        var del = new Button { Content = "✖", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 0, 0, 0) };
        var row = new Grid { Tag = root };
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        Grid.SetColumn(tbName, 0);
        Grid.SetColumn(tbRoot, 1);
        Grid.SetColumn(combo, 2);
        Grid.SetColumn(del, 3);
        row.Children.Add(tbName);
        row.Children.Add(tbRoot);
        row.Children.Add(combo);
        row.Children.Add(del);
        del.Click += (_, _) => _mountRows.Children.Remove(row);
        _mountRows.Children.Add(row);
        return row;
    }

    private void SaveMountRows()
    {
        var segs = new List<string>();
        foreach (var row in _mountRows.Children.OfType<Grid>())
        {
            var boxes = row.Children.OfType<TextBox>().ToList();
            var tbName = boxes.FirstOrDefault();
            var tbRoot = boxes.Skip(1).FirstOrDefault();
            var combo = row.Children.OfType<ComboBox>().FirstOrDefault();
            var label = (tbName?.Text ?? "").Trim();
            var root = (tbRoot?.Text ?? "").Trim();
            var drive = combo?.SelectedItem as string ?? "";
            if (root.Length > 0 && drive.Length >= 2)
                segs.Add((label.Length > 0 ? label + "|" : "") + root + "=" + drive);
        }
        var mounts = string.Join(";", segs);
        try
        {
            ConfigStore.SaveMounts(Paths.ConfigFile, mounts);
            ReloadConfig();
            AppendLog(mounts.Length == 0
                ? "✅ 已保存挂载清单（空 = 默认双盘：个人空间 + 团队文档）"
                : "✅ 已保存挂载清单：" + mounts + "（断开重挂后生效）");
            RefreshUi();
        }
        catch (Exception ex) { AppendLog("❌ 保存挂载清单失败：" + ex.Message); }
    }

    /// <summary>“水流”动画：带目录名的胶囊从中间挂载按钮飞到右侧新行（官方 Animation API，target=控件本体）。</summary>
    private async void FlyChip(string text, Control from, Control to)
    {
        try
        {
            var start = from.TranslatePoint(new Point(from.Bounds.Width / 2, from.Bounds.Height / 2), _mountOverlay);
            var end = to.TranslatePoint(new Point(Math.Min(to.Bounds.Width / 2, 60), to.Bounds.Height / 2), _mountOverlay);
            if (start is null || end is null) return;
            var chip = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x58, 0x65, 0xF2)),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 4, 10, 4),
                Child = new TextBlock { Text = "📁 " + text, Foreground = Brushes.White, FontSize = 12 }
            };
            chip.RenderTransform = new TranslateTransform(start.Value.X, start.Value.Y);
            _mountOverlay.Children.Add(chip);
            var anim = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(450),
                Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
                Children =
                {
                    new KeyFrame
                    {
                        KeyTime = TimeSpan.Zero,
                        Setters =
                        {
                            new Setter(TranslateTransform.XProperty, start.Value.X),
                            new Setter(TranslateTransform.YProperty, start.Value.Y),
                            new Setter(Visual.OpacityProperty, 1.0)
                        }
                    },
                    new KeyFrame { KeyTime = TimeSpan.FromMilliseconds(360), Setters = { new Setter(Visual.OpacityProperty, 1.0) } },
                    new KeyFrame
                    {
                        KeyTime = TimeSpan.FromMilliseconds(450),
                        Setters =
                        {
                            new Setter(TranslateTransform.XProperty, end.Value.X),
                            new Setter(TranslateTransform.YProperty, end.Value.Y),
                            new Setter(Visual.OpacityProperty, 0.0)
                        }
                    }
                }
            };
            // 兜底：无论动画是否完成，700ms 后必移除（防胶囊残留）
            var cleanup = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            cleanup.Tick += (_, _) => { cleanup.Stop(); _mountOverlay.Children.Remove(chip); };
            cleanup.Start();
            await anim.RunAsync(chip);
            cleanup.Stop();
            _mountOverlay.Children.Remove(chip);
        }
        catch { }
    }

    /// <summary>刷新左侧目录树：第一层 = 全部网盘组（子级展开时懒加载）。</summary>
    private async Task RefreshMountTreeAsync()
    {
        if (string.IsNullOrWhiteSpace(_cfg.Cookie)) { _txtTreeSel.Text = "尚未登录，请先在主页登录。"; return; }
        _txtTreeSel.Text = "正在加载目录树……";
        try
        {
            EnsureBackend();
            var groups = await _client!.ListGroupsAsync();
            var roots = new System.Collections.ObjectModel.ObservableCollection<MountTreeNode>();
            foreach (var g in groups)
            {
                var node = new MountTreeNode { Name = g.Name, Path = g.Name, GroupId = g.GroupId, FolderId = 0 };
                node.Children.Add(new MountTreeNode { Name = "…", Loaded = true }); // 占位：让 ▶ 箭头先显示
                roots.Add(node);
                _ = LoadTreeNodeChildrenAsync(node); // 预载二级目录：展开组即可见子目录
            }
            _treeMounts.ItemsSource = roots;
            _txtTreeSel.Text = "目录树已加载（点 ▶ 展开子目录；选中后可挂载/新建）";
        }
        catch (Exception ex) { _txtTreeSel.Text = "❌ 加载失败：" + ex.Message; }
    }

    /// <summary>懒加载：展开节点时拉取其子目录（只拉一次；刷新按钮重建整棵树）。</summary>
    private async Task LoadTreeNodeChildrenAsync(MountTreeNode node)
    {
        if (node.Loaded) return;
        node.Loaded = true;
        node.Children.Clear();
        try
        {
            EnsureBackend();
            var entries = await _client!.ListDirAsync(node.GroupId, node.FolderId);
            foreach (var e in entries.Where(x => x.IsDir))
            {
                var child = new MountTreeNode
                {
                    Name = e.Name,
                    Path = node.Path + "/" + e.Name,
                    GroupId = e.GroupId > 0 ? e.GroupId : node.GroupId,
                    FolderId = e.Id,
                };
                child.Children.Add(new MountTreeNode { Name = "…", Loaded = true });
                node.Children.Add(child);
            }
            // 空目录也保留展开箭头（旋转 90° 的展开态），而不是让 ▶ 消失
            if (node.Children.Count == 0)
                node.Children.Add(new MountTreeNode { Name = "（空）", Path = "", Loaded = true });
        }
        catch (Exception ex)
        {
            node.Children.Add(new MountTreeNode { Name = "⚠ " + ex.Message, Loaded = true });
        }
    }

    /// <summary>在选中的目录下新建云端文件夹（立即生效，并刷新该节点的子级）。</summary>
    private async Task NewTreeFolderAsync()
    {
        if (_treeMounts.SelectedItem is not MountTreeNode n)
        {
            AppendLog("请先在左侧目录树选中要在哪个目录下新建文件夹");
            return;
        }
        var name = await PromptAsync("新建文件夹", $"在「{n.Path}」下新建文件夹，名称：");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            EnsureBackend();
            await _client!.MkdirAsync(n.GroupId, n.FolderId, name);
            AppendLog("✅ 已创建：" + n.Path + "/" + name);
            n.Loaded = false;
            await LoadTreeNodeChildrenAsync(n);
        }
        catch (Exception ex) { AppendLog("❌ 创建失败：" + ex.Message); }
    }

    /// <summary>简单文本输入对话框（确定返回输入，取消返回 null）。</summary>
    private async Task<string?> PromptAsync(string title, string hint)
    {
        var input = new TextBox { PlaceholderText = "名称", Width = 320 };
        var tcs = new TaskCompletionSource<string?>();
        var ok = new Button { Content = "确定" };
        var cancel = new Button { Content = "取消" };
        var w = new Window
        {
            Title = title, Width = 400, Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false, ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(16), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap },
                    input,
                    new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { ok, cancel } }
                }
            }
        };
        ok.Click += (_, _) => { tcs.TrySetResult(input.Text?.Trim()); w.Close(); };
        cancel.Click += (_, _) => { tcs.TrySetResult(null); w.Close(); };
        await w.ShowDialog(this);
        return await tcs.Task;
    }

    /// <summary>找一个空闲盘符（从 Z: 往下找，同时避开清单里已选的盘符）。</summary>
    private string NextFreeDrive()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _mountRows.Children.OfType<Grid>())
        {
            if (row.Children.OfType<ComboBox>().FirstOrDefault()?.SelectedItem is string d)
                used.Add(d);
        }
        for (var c = 'Z'; c >= 'D'; c--)
        {
            var d = c + ":";
            if (used.Contains(d)) continue;
            try { if (!Directory.Exists(d + "\\")) return d; } catch { return d; }
        }
        return "Z:";
    }

    // ---------------- 缓存管理 ----------------

    /// <summary>刷新缓存占用数值（设置页右侧常驻显示）：上传暂存 + 回收站。</summary>
    private void UpdateCacheStats()
    {
        try
        {
            long tmp = 0, rec = 0; var tmpN = 0; var recN = 0;
            foreach (var f in Directory.EnumerateFiles(_cfg.CacheRoot, "wpsmount-*.tmp"))
            { try { tmp += new System.IO.FileInfo(f).Length; tmpN++; } catch { } }
            var recDir = Path.Combine(_cfg.CacheRoot, "wpsmount-recycle");
            if (Directory.Exists(recDir))
                foreach (var f in Directory.EnumerateFiles(recDir, "*", SearchOption.AllDirectories))
                { try { rec += new System.IO.FileInfo(f).Length; recN++; } catch { } }
            _txtCacheTmp.Text = tmpN + " 个 · " + (tmp / 1024.0 / 1024.0).ToString("F1") + " MB";
            _txtCacheRec.Text = recN + " 个 · " + (rec / 1024.0 / 1024.0).ToString("F1") + " MB";
        }
        catch { _txtCacheTmp.Text = "—"; _txtCacheRec.Text = "—"; }
    }

    /// <summary>手动清理上传暂存：只清 1 小时前的（正在上传/失败待重试的不受影响，被占用的自动跳过）。</summary>
    private void CleanCacheNow()
    {
        try
        {
            var freed = 0L; var n = 0;
            foreach (var f in Directory.EnumerateFiles(_cfg.CacheRoot, "wpsmount-*.tmp"))
            {
                try
                {
                    if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalHours < 1) continue;
                    freed += new System.IO.FileInfo(f).Length;
                    File.Delete(f); n++;
                }
                catch { }
            }
            AppendLog(n > 0
                ? $"🧹 已清理 {n} 个上传暂存，释放 {freed / 1024.0 / 1024.0:F1} MB"
                : "没有可清理的上传暂存（1 小时内的会保留，正在上传/待重试不受影响）");
            UpdateCacheStats();
        }
        catch (Exception ex) { AppendLog("❌ 清理失败：" + ex.Message); }
    }

    private async Task RunSetPasswordAsync()
    {
        var w = new Window
        {
            Title = "设置挂载密码", Width = 400, Height = 230,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
        };
        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(new TextBlock { Text = "新密码：" });
        var p1 = new TextBox { PasswordChar = '•', Margin = new Thickness(0, 4, 0, 12) };
        sp.Children.Add(p1);
        sp.Children.Add(new TextBlock { Text = "确认密码：" });
        var p2 = new TextBox { PasswordChar = '•', Margin = new Thickness(0, 4, 0, 14) };
        sp.Children.Add(p2);
        var ok = new Button { Content = "保存", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Thickness(0, 0, 10, 0) };
        var cancel = new Button { Content = "取消", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var bp = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        bp.Children.Add(ok); bp.Children.Add(cancel);
        sp.Children.Add(bp);
        w.Content = sp;
        var tcs = new TaskCompletionSource<bool>();
        ok.Click += (_, _) => tcs.TrySetResult(true);
        cancel.Click += (_, _) => tcs.TrySetResult(false);
        _ = w.ShowDialog(this);
        var confirmed = await tcs.Task;
        try { w.Close(); } catch { }
        if (!confirmed) return;
        if (string.IsNullOrEmpty(p1.Text) || p1.Text != p2.Text) { AppendLog("❌ 密码为空或两次不一致"); return; }
        ConfigStore.SaveDavPassword(Paths.ConfigFile, p1.Text);
        ReloadConfig();
        AppendLog("✅ 挂载密码已更新");
    }

    private async Task RunCheckAsync()
    {
        if (string.IsNullOrWhiteSpace(_cfg.Cookie)) { AppendLog("❌ 尚未登录"); return; }
        ShowPage(3);
        try
        {
            var client = BuildClient();
            var info = await client.CheckLoginAsync();
            var groups = await client.ListGroupsAsync();
            AppendLog($"✅ 登录有效 userid={info.UserId} companyid={info.CompanyId}");
            var personal = groups.Where(g => g.Kind == "personal").Select(g => g.Name).ToList();
            var team = groups.Where(g => g.Kind != "personal").Select(g => g.Name).ToList();
            AppendLog($"✅ 个人空间 {personal.Count} 个：" + string.Join("，", personal));
            AppendLog($"✅ 团队 {team.Count} 个：" + string.Join("，", team));
            // 诊断：列出「我的企业文档」根目录的真实云端清单（对比 Explorer 视图）
            var corp = groups.FirstOrDefault(g => g.Kind == "personal" && g.Name.Contains("企业文档"));
            if (corp != null)
            {
                var files = await client.ListDirAsync(corp.GroupId, 0);
                AppendLog($"📋 「{corp.Name}」根目录云端清单（{files.Count} 项）：");
                foreach (var f in files)
                    AppendLog($"   [{(f.IsDir ? "目录" : "文件")}] {f.Name}  id={f.Id}  size={f.Size}");
            }
            AppendLog(_server != null ? "服务：运行中 " + _cfg.Url : "服务：未启动（主页点启动服务）");
        }
        catch (Exception ex) { AppendLog("❌ 自检失败：" + ex.Message); }
    }

    private async Task RunWikiProbeAsync()
    {
        if (_busy || string.IsNullOrWhiteSpace(_cfg.Cookie)) { AppendLog("❌ 尚未登录"); return; }
        _busy = true; RefreshUi();
        ShowPage(3);
        try
        {
            var r = await LoginWizard.ProbeWikiAsync(_cfg.Cookie, s => AppendLog("  " + s));
            foreach (var line in (r.Message ?? "").Split('\n'))
                AppendLog("  " + line);
            AppendLog(r.Ok ? "✅ 抓到了关键请求！把以上内容发我。" : "⚠ 没抓到匹配请求——请在浏览器里点开「团队文档 → 知识库」后重试。");
        }
        catch (Exception ex) { AppendLog("❌ 抓包失败：" + ex.Message); }
        finally { _busy = false; RefreshUi(); }
    }

    private async Task RunProbeAsync()
    {
        if (_busy || string.IsNullOrWhiteSpace(_cfg.Cookie)) { AppendLog("❌ 尚未登录"); return; }
        _busy = true; RefreshUi();
        AppendLog("正在探测团队文档（知识库）接口……");
        ShowPage(3);
        try
        {
            foreach (var line in await BuildClient().ProbeTeamSpacesAsync())
                AppendLog("  " + line.Replace("\n", "\n  "));
            AppendLog("把上面的结果发给开发者，用于接入「知识库」团队文档。");
        }
        catch (Exception ex) { AppendLog("❌ 探测失败：" + ex.Message); }
        finally { _busy = false; RefreshUi(); }
    }

    private async Task RunUpdateCheckAsync()
    {
        if (_busy) return;
        _busy = true; RefreshUi();
        _lbDeps.Items.Clear();
        AppendLog("正在查询开源组件更新（NuGet 官方源）……");
        try
        {
            var deps = await UpdateChecker.CheckAsync();
            foreach (var d in deps)
                _lbDeps.Items.Add(new TextBlock
                {
                    Text = $"{d.Id}   当前 {d.Current}   最新 {d.Latest}   [{d.License}]   {d.Status}",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                });
            var upd = deps.Count(d => d.Status.StartsWith("有新版本"));
            AppendLog(upd == 0
                ? "✅ 所有开源组件均为最新"
                : $"ℹ {upd} 个开源组件有新版本，需要升级时随时告诉我");
        }
        catch (Exception ex) { AppendLog("❌ 更新检查失败：" + ex.Message); }
        finally { _busy = false; RefreshUi(); }
    }

    /// <summary>一键升级全部组件：升级 NuGet 包 → 重新编译 → 部署 → 重启（由 upgrade.ps1 接管，编译失败则不部署）。</summary>
    private async Task RunUpdateAllAsync()
    {
        if (_busy) return;
        var candidates = new[]
        {
            @"G:\AgentProjects\codearts\wps-mount\desktop",
            Path.GetFullPath(Path.Combine(Paths.BaseDir, "..", "..", "desktop")),
        };
        var desktop = candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, "WpsMount.csproj"))
                                                     && File.Exists(Path.Combine(d, "upgrade.ps1")));
        if (desktop == null)
        {
            AppendLog("❌ 未找到源码目录（WpsMount.csproj + upgrade.ps1），无法自动升级；请手动更新");
            return;
        }
        if (!await ConfirmAsync("一键升级全部",
                "将升级全部 NuGet 组件 → 重新编译 → 部署并重启应用。\n编译失败会自动中止且不影响当前版本。继续？"))
            return;
        AppendLog("🚀 开始一键升级全部组件（升级 → 编译 → 部署 → 重启）……");
        try
        {
            var runDir = Paths.BaseDir.TrimEnd(Path.DirectorySeparatorChar);
            Process.Start(new ProcessStartInfo("powershell.exe")
            {
                Arguments = $"-ExecutionPolicy Bypass -File \"{Path.Combine(desktop, "upgrade.ps1")}\" -RunDir \"{runDir}\"",
                UseShellExecute = false,
            });
            _forceClose = true; // 升级脚本会杀进程重启，跳过“等待上传完成”的退出确认
            Close();
        }
        catch (Exception ex) { AppendLog("❌ 启动升级脚本失败：" + ex.Message); }
    }

    /// <summary>简单确认对话框（确定返回 true，取消返回 false）。</summary>
    private async Task<bool> ConfirmAsync(string title, string hint)
    {
        var tcs = new TaskCompletionSource<bool>();
        var ok = new Button { Content = "继续", Classes = { "primary" } };
        var cancel = new Button { Content = "取消" };
        var w = new Window
        {
            Title = title, Width = 420, Height = 190,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false, ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(16), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Children = { ok, cancel }
                    }
                }
            }
        };
        ok.Click += (_, _) => { tcs.TrySetResult(true); w.Close(); };
        cancel.Click += (_, _) => { tcs.TrySetResult(false); w.Close(); };
        w.Closed += (_, _) => tcs.TrySetResult(false);
        await w.ShowDialog(this);
        return await tcs.Task;
    }
}
