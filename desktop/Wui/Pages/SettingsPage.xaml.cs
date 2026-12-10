using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using WpsMount;

namespace WpsMount.Wui.Pages
{
    /// <summary>设置页：语言/关闭行为/密码/挂载模式/防卡死参数/缓存/限速/自启/工具。逻辑从旧 Avalonia MainWindow 移植。</summary>
    public sealed partial class SettingsPage : Page
    {
        private bool _suppress;   // 初始化下拉框时禁止触发保存
        private bool _busy;

        public SettingsPage()
        {
            InitializeComponent();
            LoadSettings();
        }

        private void LoadSettings()
        {
            _suppress = true;
            var cfg = Backend.Config;
            CmbLang.ItemsSource = new List<string> { "中文", "English" };
            CmbLang.SelectedIndex = cfg.Language == "en" ? 1 : 0;
            CmbCloseAction.ItemsSource = new List<string> { "最小化到托盘（推荐）", "直接退出" };
            CmbCloseAction.SelectedIndex = cfg.CloseAction == "exit" ? 1 : 0;
            CmbFsMode.ItemsSource = new List<string> { "自动（推荐）", "本地磁盘（WinFsp）", "网络盘（WebDAV）" };
            CmbFsMode.SelectedIndex = cfg.FsMode switch { "winfsp" => 1, "webdav" => 2, _ => 0 };
            NumUp.Text = cfg.UploadSpeedMB > 0 ? cfg.UploadSpeedMB.ToString("0.##") : "0";
            NumDown.Text = cfg.DownloadSpeedMB > 0 ? cfg.DownloadSpeedMB.ToString("0.##") : "0";
            NumStall.Text = cfg.DownloadStallSec.ToString();
            NumDelete.Text = cfg.DeleteTimeoutSec.ToString();
            NumCache.Text = cfg.CacheTtl.ToString();
            TxtCacheDir.Text = cfg.CacheDir;
            ChkAuto.IsThreeState = false;
            ChkAuto.IsChecked = Autostart.IsInstalled;
            _suppress = false;
            UpdateCacheStats();
        }

        public void CmbLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress) return;
            var code = CmbLang.SelectedIndex == 1 ? "en" : "zh";
            try { ConfigStore.SaveLanguage(Paths.ConfigFile, code); } catch (Exception ex) { Backend.AppendLog("❌ 保存语言失败：" + ex.Message); }
            Backend.ReloadConfig();
            Backend.AppendLog("✅ 界面语言已切换：" + (code == "en" ? "English" : "中文") + "（重启应用后全部页面生效）");
        }

        public void CmbCloseAction_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress) return;
            var act = CmbCloseAction.SelectedIndex == 1 ? "exit" : "tray";
            try { ConfigStore.SaveCloseAction(Paths.ConfigFile, act); } catch (Exception ex) { Backend.AppendLog("❌ 保存失败：" + ex.Message); }
            Backend.ReloadConfig();
            Backend.AppendLog(act == "exit" ? "✅ 关闭按钮已设为：直接退出" : "✅ 关闭按钮已设为：最小化到托盘");
        }

        public void CmbFsMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress) return;
            var mode = CmbFsMode.SelectedIndex switch { 1 => "winfsp", 2 => "webdav", _ => "auto" };
            var label = CmbFsMode.SelectedIndex switch { 1 => "本地磁盘（WinFsp）", 2 => "网络盘（WebDAV）", _ => "自动" };
            try { ConfigStore.SaveFsMode(Paths.ConfigFile, mode); } catch (Exception ex) { Backend.AppendLog("❌ 保存失败：" + ex.Message); }
            Backend.ReloadConfig();
            Backend.AppendLog("✅ 挂载模式已设为：" + label + "（下次挂载生效）");
        }

        public void BtnBehavior_Click(object sender, RoutedEventArgs e)
        {
            var stall = (int)ParseSpeed(NumStall.Text); if (stall <= 0) stall = 30;
            var del = (int)ParseSpeed(NumDelete.Text); if (del <= 0) del = 300;
            var cache = (int)ParseSpeed(NumCache.Text); if (cache < 0) cache = 0;
            try
            {
                ConfigStore.SaveBehavior(Paths.ConfigFile, cache, stall, del);
                Backend.ReloadConfig();
                Backend.AppendLog($"✅ 已保存防卡死/缓存参数：下载停滞 {stall}s、删除超时 {del}s、目录缓存 {cache}s（重启应用后生效）");
            }
            catch (Exception ex) { Backend.AppendLog("❌ 保存失败：" + ex.Message); }
        }

        public void BtnSpeed_Click(object sender, RoutedEventArgs e)
        {
            var up = ParseSpeed(NumUp.Text);
            var down = ParseSpeed(NumDown.Text);
            try
            {
                ConfigStore.SaveSpeeds(Paths.ConfigFile, up, down);
                Backend.ReloadConfig();
                SpeedLimits.Upload.Limit = (long)(up * 1048576);
                SpeedLimits.Download.Limit = (long)(down * 1048576);
                Backend.AppendLog(up <= 0 && down <= 0
                    ? "✅ 已保存：上行/下行均不限速（跑满带宽）"
                    : $"✅ 已保存限速：上行 {FormatSpeed(up)}、下行 {FormatSpeed(down)}（立即生效）");
            }
            catch (Exception ex) { Backend.AppendLog("❌ 保存限速失败：" + ex.Message); }
        }

        public void BtnCacheDir_Click(object sender, RoutedEventArgs e)
        {
            var dir = (TxtCacheDir.Text ?? "").Trim();
            try
            {
                if (dir.Length > 0) Directory.CreateDirectory(dir); // 笔误当场暴露
                ConfigStore.SaveCacheDir(Paths.ConfigFile, dir);
                Backend.ReloadConfig();
                Backend.AppendLog(dir.Length == 0
                    ? "✅ 缓存放目录已恢复为系统临时目录（重启应用后生效）"
                    : "✅ 缓存放目录已保存：" + dir + "（重启应用后生效）");
                UpdateCacheStats();
            }
            catch (Exception ex) { Backend.AppendLog("❌ 保存失败：" + ex.Message); }
        }

        public void BtnCacheClean_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var cfg = Backend.Config;
                var freed = 0L; var n = 0;
                foreach (var f in Directory.EnumerateFiles(cfg.CacheRoot, "wpsmount-*.tmp"))
                {
                    try
                    {
                        if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalHours < 1) continue;
                        freed += new FileInfo(f).Length;
                        File.Delete(f); n++;
                    }
                    catch { }
                }
                Backend.AppendLog(n > 0
                    ? $"🧹 已清理 {n} 个上传暂存，释放 {freed / 1024.0 / 1024.0:F1} MB"
                    : "没有可清理的上传暂存（1 小时内的会保留，正在上传/待重试不受影响）");
                UpdateCacheStats();
            }
            catch (Exception ex) { Backend.AppendLog("❌ 清理失败：" + ex.Message); }
        }

        /// <summary>刷新缓存占用数值：上传暂存 + 回收站。</summary>
        private void UpdateCacheStats()
        {
            try
            {
                var cfg = Backend.Config;
                long tmp = 0, rec = 0; var tmpN = 0; var recN = 0;
                foreach (var f in Directory.EnumerateFiles(cfg.CacheRoot, "wpsmount-*.tmp"))
                { try { tmp += new FileInfo(f).Length; tmpN++; } catch { } }
                var recDir = Path.Combine(cfg.CacheRoot, "wpsmount-recycle");
                if (Directory.Exists(recDir))
                    foreach (var f in Directory.EnumerateFiles(recDir, "*", SearchOption.AllDirectories))
                    { try { rec += new FileInfo(f).Length; recN++; } catch { } }
                TxtCacheTmp.Text = tmpN + " 个 · " + (tmp / 1024.0 / 1024.0).ToString("F1") + " MB";
                TxtCacheRec.Text = recN + " 个 · " + (rec / 1024.0 / 1024.0).ToString("F1") + " MB";
            }
            catch { TxtCacheTmp.Text = "—"; TxtCacheRec.Text = "—"; }
        }

        public async void ChkAuto_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppress) return;
            try
            {
                if (ChkAuto.IsChecked == true) { Autostart.Install(); Backend.AppendLog("✅ 已开启开机自启"); }
                else { Autostart.Uninstall(); Backend.AppendLog("✅ 已关闭开机自启"); }
            }
            catch (Exception ex) { Backend.AppendLog("❌ 开机自启设置失败：" + ex.Message); }
            await Task.Delay(200);
            _suppress = true;
            ChkAuto.IsChecked = Autostart.IsInstalled;
            _suppress = false;
        }

        public async void BtnPassword_Click(object sender, RoutedEventArgs e)
        {
            var p1 = new PasswordBox { PlaceholderText = "新密码" };
            var p2 = new PasswordBox { PlaceholderText = "确认密码", Margin = new Thickness(0, 8, 0, 0) };
            var sp = new StackPanel { Spacing = 4 };
            sp.Children.Add(new TextBlock { Text = "留空保存 = 清除密码（网络盘模式将要求无密码访问）" });
            sp.Children.Add(p1);
            sp.Children.Add(p2);
            var dlg = new ContentDialog
            {
                Title = "设置挂载密码",
                Content = sp,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                XamlRoot = XamlRoot,
            };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary)
            {
                if (string.IsNullOrEmpty(p1.Password) || p1.Password != p2.Password)
                { Backend.AppendLog("❌ 密码为空或两次不一致"); return; }
                ConfigStore.SaveDavPassword(Paths.ConfigFile, p1.Password);
                Backend.ReloadConfig();
                Backend.AppendLog("✅ 挂载密码已更新");
            }
        }

        public void BtnFolder_Click(object sender, RoutedEventArgs e)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { Arguments = "\"" + Paths.BaseDir + "\"" }); } catch { }
        }

        public async void BtnCheck_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(Backend.Config.Cookie)) { Backend.AppendLog("❌ 尚未登录"); return; }
            try
            {
                var client = Backend.BuildClient();
                var info = await client.CheckLoginAsync();
                var groups = await client.ListGroupsAsync();
                Backend.AppendLog($"✅ 登录有效 userid={info.UserId} companyid={info.CompanyId}");
                var personal = groups.Where(g => g.Kind == "personal").Select(g => g.Name).ToList();
                var team = groups.Where(g => g.Kind != "personal").Select(g => g.Name).ToList();
                Backend.AppendLog($"✅ 个人空间 {personal.Count} 个：" + string.Join("，", personal));
                Backend.AppendLog($"✅ 团队 {team.Count} 个：" + string.Join("，", team));
                var corp = groups.FirstOrDefault(g => g.Kind == "personal" && g.Name.Contains("企业文档"));
                if (corp != null)
                {
                    var files = await client.ListDirAsync(corp.GroupId, 0);
                    Backend.AppendLog($"📋 「{corp.Name}」根目录云端清单（{files.Count} 项）：");
                    foreach (var f in files)
                        Backend.AppendLog($"   [{(f.IsDir ? "目录" : "文件")}] {f.Name}  id={f.Id}  size={f.Size}");
                }
                Backend.AppendLog(Backend.Server != null ? "服务：运行中 " + Backend.Config.Url : "服务：未启动（主页点启动服务）");
            }
            catch (Exception ex) { Backend.AppendLog("❌ 自检失败：" + ex.Message); }
        }

        public async void BtnProbe_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || string.IsNullOrWhiteSpace(Backend.Config.Cookie)) { Backend.AppendLog("❌ 尚未登录"); return; }
            _busy = true;
            Backend.AppendLog("正在探测团队文档（知识库）接口……");
            try
            {
                foreach (var line in await Backend.BuildClient().ProbeTeamSpacesAsync())
                    Backend.AppendLog("  " + line.Replace("\n", "\n  "));
                Backend.AppendLog("把上面的结果发给开发者，用于接入「知识库」团队文档。");
            }
            catch (Exception ex) { Backend.AppendLog("❌ 探测失败：" + ex.Message); }
            finally { _busy = false; }
        }

        public async void BtnWikiProbe_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || string.IsNullOrWhiteSpace(Backend.Config.Cookie)) { Backend.AppendLog("❌ 尚未登录"); return; }
            _busy = true;
            try
            {
                var r = await LoginWizard.ProbeWikiAsync(Backend.Config.Cookie, s => Backend.AppendLog("  " + s));
                foreach (var line in (r.Message ?? "").Split('\n'))
                    Backend.AppendLog("  " + line);
                Backend.AppendLog(r.Ok ? "✅ 抓到了关键请求！把以上内容发我。" : "⚠ 没抓到匹配请求——请在浏览器里点开「团队文档 → 知识库」后重试。");
            }
            catch (Exception ex) { Backend.AppendLog("❌ 抓包失败：" + ex.Message); }
            finally { _busy = false; }
        }

        public void BtnExit_Click(object sender, RoutedEventArgs e)
        {
            App.MainWindow?.Close();
        }

        private static double ParseSpeed(string? text)
        {
            var s = (text ?? "").Trim().TrimEnd('m', 'M', 'b', 'B', '/', 's', 'S').Trim();
            return double.TryParse(s, out var v) ? v : 0;
        }

        private static string FormatSpeed(double mbps) => mbps <= 0 ? "不限速" : mbps.ToString("0.##") + " MB/s";
    }
}
