using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Fsp;
using WpsMount;

namespace WpsMount.Wui
{
    /// <summary>后端单例：配置 / WPS 客户端 / WebDAV 服务树 / 上传队列 / 已挂载盘 / 全局日志。
    /// 从旧 Avalonia MainWindow 移植的后端操作（登录/服务/挂载/断开）集中于此，供各页面调用。</summary>
    internal static class Backend
    {
        /// <summary>配置加载兜底：任何异常（如历史版本遗留的只读目录问题）都回退默认配置，
        /// 绝不让 TypeInitializationException 冻结整个 UI（表现为"点什么都没反应"）。</summary>
        private static AppConfig LoadConfigSafe()
        {
            try { return AppConfig.Load(Paths.ConfigFile, create: true); }
            catch (Exception ex)
            {
                try { File.AppendAllText(Paths.LogFile, $"[{DateTime.Now:HH:mm:ss}] 配置加载失败（使用默认配置）：{ex.Message}\n"); } catch { }
                return new AppConfig();
            }
        }

        public static AppConfig Config = LoadConfigSafe();
        public static WebDavServer? Server;
        public static IWpsClient? Client;
        public static DavTree? Tree;
        public static UploadQueue? Queue;
        public static readonly List<(Fsp.FileSystemHost Host, string Drive, UploadQueue Queue)> Mounts = new();

        public static event Action<string>? Log;
        public static void AppendLog(string message)
        {
            var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            try { File.AppendAllText(Paths.LogFile, line + Environment.NewLine); } catch { }
            Log?.Invoke(line);
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        /// <summary>修剪进程工作集（GC 压缩 + 换出不活跃页，托盘后台时压低内存占用）。</summary>
        public static void TrimMemory()
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
            }
            catch { }
        }

        public static void ReloadConfig() => Config = AppConfig.Load(Paths.ConfigFile, create: true);

        public static IWpsClient BuildClient() =>
            new WpsClient(Config.Cookie, Config.UserAgent, Config.Mode, Config.CompanyId, Config.HttpTimeout);

        /// <summary>确保后端组件就绪；同时清理 24h 以上的上传暂存孤儿。</summary>
        public static void EnsureBackend()
        {
            if (Client != null && Tree != null && Queue != null) return;
            try
            {
                foreach (var f in Directory.EnumerateFiles(Config.CacheRoot, "wpsmount-*.tmp"))
                {
                    try
                    {
                        if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalHours > 24)
                            File.Delete(f);
                    }
                    catch { }
                }
            }
            catch { }
            Client = BuildClient();
            Tree = new DavTree(Client, Config.CacheTtl, string.IsNullOrWhiteSpace(Config.RootGroup) ? "personal" : Config.RootGroup);
            Queue = new UploadQueue(Client, Tree, s => AppendLog(s), deleteTimeoutSec: Config.DeleteTimeoutSec);
        }

        /// <summary>当前挂载计划（挂载清单为空时回退默认双盘：个人空间用具体组——聚合虚拟根不可写）。</summary>
        public static List<(string Label, string Root, string Drive)> MountPlan()
        {
            var plan = Config.MountList();
            if (plan.Count == 0)
                plan = new List<(string, string, string)>
                {
                    ("个人空间", "我的企业文档", Config.Drive),
                    ("团队文档", "team", Config.DriveTeam),
                };
            return plan;
        }

        public static bool AnyDriveMounted()
        {
            try { return Mounts.Count > 0 || MountPlan().Any(p => Directory.Exists(p.Drive + "\\")); }
            catch { return false; }
        }

        // ---------------- 服务 ----------------

        public static void StartServer()
        {
            if (Server != null) { AppendLog("服务已在运行：" + Config.Url); return; }
            if (string.IsNullOrWhiteSpace(Config.Cookie)) { AppendLog("❌ 尚未登录，请先登录"); return; }
            EnsureBackend();
            Server = new WebDavServer(Config, Client!, Tree!);
            Server.Start();
            AppendLog("✅ 服务已启动：" + Config.Url);
            AppendLog("   点击【一键挂载】即可在资源管理器里使用。");
        }

        public static async Task StopServerAsync()
        {
            var s = Server;
            if (s == null) return;
            Server = null;
            try { await Queue?.StopAsync(TimeSpan.FromSeconds(60))!; } catch { }
            try { s.Stop(); } catch { }
            AppendLog("■ 服务已停止");
        }

        // ---------------- 登录 ----------------

        public static async Task<LoginResult> RunLoginAsync()
        {
            try
            {
                AppendLog("正在打开浏览器登录 WPS……");
                var r = await LoginWizard.RunAsync(Config.Mode);
                if (r.Ok)
                {
                    // 关键修复：登录成功后必须把 Cookie 写进配置文件并重载——
                    // 之前 SaveAuth 从未被调用，Cookie 只存在于返回值里，丢弃后 UI 仍显示"未登录"，
                    // 用户感知为"登录没反应"。
                    try { ConfigStore.SaveAuth(Paths.ConfigFile, r.Cookie, r.UserAgent, r.CompanyId); }
                    catch (Exception sex) { AppendLog("⚠ Cookie 写入配置失败：" + sex.Message); }
                    ReloadConfig();
                    if (string.IsNullOrWhiteSpace(Config.Cookie))
                        AppendLog("⚠ 配置重载后 Cookie 为空，请检查配置文件：" + Paths.ConfigFile);
                    AppendLog("✅ 登录成功，Cookie 已保存到 " + Paths.ConfigFile);
                }
                else AppendLog("❌ 登录未完成：" + r.Message);
                return r;
            }
            catch (Exception ex)
            {
                AppendLog("❌ 登录失败：" + ex.Message);
                return new LoginResult { Ok = false, Message = ex.Message };
            }
        }

        // ---------------- 挂载 / 断开 ----------------

        public static async Task RunMountAsync()
        {
            var plan = MountPlan();
            AppendLog($"正在挂载 {plan.Count} 个盘……");
            if (Mounts.Count > 0) { AppendLog("盘已挂载（如需重挂请先断开）"); return; }
            if (string.IsNullOrWhiteSpace(Config.Cookie)) { AppendLog("❌ 尚未登录，请先登录"); return; }

            var mode = Config.FsMode;
            if (mode == "auto" && WinFspMount.Installed()) mode = "winfsp";
            if (mode == "winfsp")
            {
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
            var okAny = false;
            foreach (var (label, root, drive) in plan)
            {
                var tree = new DavTree(Client!, Config.CacheTtl, root);
                var queue = new UploadQueue(Client!, tree, s => AppendLog(s), deleteTimeoutSec: Config.DeleteTimeoutSec);
                var (h, actual) = MountWithFallback(tree, queue, drive, label);
                if (h != null)
                {
                    Mounts.Add((h, actual, queue));
                    okAny = true;
                    AppendLog($"✅ 已挂载为本地磁盘 {actual}（{root}{(label.Length > 0 ? " · " + label : "")}）");
                }
                else AppendLog($"⚠ 挂载失败（{root}，所有候选盘符均不可用）");
            }
                if (okAny)
                {
                    try { System.Diagnostics.Process.Start("explorer.exe"); } catch { }
                    return;
                }
                AppendLog("⚠ 本地磁盘模式挂载失败（检查 WinFsp 是否安装）");
                return;
            }

            if (Server == null) { AppendLog("❌ 请先【启动服务】再挂载"); return; }
            var (ok, msg) = MountHelper.MountDrive(Config, Config.Drive);
            AppendLog((ok ? "✅ " : "❌ ") + msg);
        }

        public static void RunUnmountAll()
        {
            foreach (var d in Mounts.Select(m => m.Drive).Distinct().ToList())
            {
                var m = Mounts.FirstOrDefault(x => x.Drive == d);
                if (m.Host != null)
                {
                    try { m.Host.Dispose(); } catch { }
                    Mounts.RemoveAll(x => x.Drive == d);
                    AppendLog("🔌 已断开 " + d);
                }
            }
            foreach (var p in MountPlan().Select(p => p.Drive).Distinct())
            {
                var (ok, msg) = MountHelper.UnmountDrive(p);
                if (ok) AppendLog("🔌 已断开 " + p + "：" + msg);
            }
        }

        /// <summary>盘符回退挂载：复用 FspFs 的 TryMount（含预检/卷诊断/MountEx 16 线程）。</summary>
        private static (Fsp.FileSystemHost?, string) MountWithFallback(DavTree tree, UploadQueue queue, string drive, string label)
        {
            var candidates = new List<string> { drive };
            for (var c = 'Z'; c >= 'D'; c--)
            {
                var d = c + ":";
                if (!candidates.Contains(d)) candidates.Add(d);
            }
            foreach (var d in candidates)
            {
                var host = WinFspMount.TryMount(Config, Client!, tree, queue, d, s => AppendLog(s), out var msg, label);
                if (host != null) return (host, d);
                AppendLog($"⚠ 挂载 {d} 失败：{msg}");
            }
            return (null, drive);
        }
    }
}
