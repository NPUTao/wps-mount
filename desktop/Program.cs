using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;

namespace WpsMount;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var arg = (args.FirstOrDefault() ?? "").ToLowerInvariant();
        return arg switch
        {
            "serve" => RunServe(),
            "mount" => RunMount(),
            "selftest" => RunSelfTest(),
            "cdptest" => RunCdpTest(),
            "fsptest" => RunFspTest(),
            "login" => RunLoginOnly(),
            "autostart" => RunAutoStart(),
            _ => RunTray(),
        };
    }

    /// <summary>开机自启入口：完整 GUI 模式 + 启动后自动挂载（旧版 serve 模式无 UI 且不挂载盘）。</summary>
    private static int RunAutoStart()
    {
        AutoStartMode = true;
        return RunTray();
    }

    private static Mutex? _single;

    /// <summary>开机自启标志：autostart 参数启动时置位，MainWindow 启动完成后自动挂载。</summary>
    internal static bool AutoStartMode;

    private static int RunTray()
    {
        // 单实例保护：已有实例（多半隐藏在托盘）时，让它弹出主窗口，自己直接退出——
        // 否则双开会抢盘符/端口/上传队列，是“越用越卡”的典型来源。
        _single = new Mutex(true, "WpsMount-SingleInstance", out var first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting("WpsMount-ShowMain").Set(); } catch { }
            return 0;
        }
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(Array.Empty<string>());
    }

    private static int RunServe()
    {
        var cfg = AppConfig.Load(Paths.ConfigFile, create: true);
        var client = new WpsClient(cfg.Cookie, cfg.UserAgent, cfg.Mode, cfg.CompanyId, cfg.HttpTimeout);
        var tree = new DavTree(client, cfg.CacheTtl, cfg.RootGroup);
        var server = new WebDavServer(cfg, client, tree);
        server.Start();
        using var done = new ManualResetEvent(false);
        done.WaitOne(); // 常驻
        return 0;
    }

    private static int RunMount()
    {
        var cfg = AppConfig.Load(Paths.ConfigFile, create: true);
        var (ok, msg) = MountHelper.MountDrive(cfg);
        try { File.WriteAllText(Path.Combine(Paths.BaseDir, "mount-result.txt"), (ok ? "OK: " : "FAIL: ") + msg); } catch { }
        return ok ? 0 : 1;
    }

    private static int RunLoginOnly()
    {
        var cfg = AppConfig.Load(Paths.ConfigFile, create: true);
        var r = LoginWizard.RunAsync(cfg.Mode).GetAwaiter().GetResult();
        if (r.Ok)
        {
            ConfigStore.SaveAuth(Paths.ConfigFile, r.Cookie, r.UserAgent, r.CompanyId);
            try { File.WriteAllText(Path.Combine(Paths.BaseDir, "login-result.txt"), "OK: 登录成功"); } catch { }
            return 0;
        }
        try { File.WriteAllText(Path.Combine(Paths.BaseDir, "login-result.txt"), "FAIL: " + r.Message); } catch { }
        return 1;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>CDP 自检：无头启动 Edge，读取 UA/Cookie（不需要登录），写入 cdptest-result.txt。</summary>
    private static int RunCdpTest()
    {
        var r = LoginWizard.SelfTestCdpAsync().GetAwaiter().GetResult();
        var text = (r.Ok ? "CDPTEST_OK: " : "CDPTEST_FAIL: ") + r.Message;
        File.WriteAllText(Path.Combine(Paths.BaseDir, "cdptest-result.txt"), text);
        return r.Ok ? 0 : 1;
    }

    /// <summary>WinFsp 真实挂载自检（不登录）：加载驱动、挂载最小卷到 W:、验证目录可见后卸载。</summary>
    private static int RunFspTest()
    {
        var lines = new List<string>();
        var ok = false;
        try
        {
            lines.Add("WinFspInstalled = " + WinFspMount.Installed());
            lines.Add("NativePreload = " + WinFspMount.EnsureNativeDll());
            lines.Add("msil 旁文件 = " + File.Exists(Path.Combine(AppContext.BaseDirectory, "winfsp-msil.dll")));

            // 诊断：从磁盘加载 winfsp-msil.dll，列出 Api 类的 DllImport 模块名
            try
            {
                var msilPath = Path.Combine(AppContext.BaseDirectory, "winfsp-msil.dll");
                var msilAsm = System.Reflection.Assembly.LoadFrom(msilPath);
                lines.Add("msil 加载成功: " + msilAsm.FullName);
                var apiType = msilAsm.GetType("Fsp.Api");
                lines.Add("Fsp.Api = " + (apiType?.FullName ?? "未找到"));
                if (apiType != null)
                    foreach (var m in apiType.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                        foreach (var attr in m.GetCustomAttributesData())
                            if (attr.AttributeType.Name == "DllImportAttribute")
                                lines.Add("  DllImport[" + m.Name + "] = " + attr.ConstructorArguments.FirstOrDefault().Value);
            }
            catch (Exception me) { lines.Add("msil 诊断失败: " + me.GetType().Name + ": " + me.Message); }

            var host = new Fsp.FileSystemHost(new MinimalFs());
            host.FileSystemName = "WpsMountTest";
            host.Prefix = "";
            var rc = host.Mount("W:");
            lines.Add("mount(W:) rc=" + rc + (rc == 0 ? " (成功)" : " (失败)"));
            if (rc == 0)
            {
                var visible = false;
                for (var i = 0; i < 25 && !visible; i++) // 最多等 5 秒
                {
                    Thread.Sleep(200);
                    visible = Directory.Exists("W:\\");
                }
                lines.Add("W:\\ 可见 = " + visible);
                ok = visible;
                host.Dispose();
                Thread.Sleep(500);
                lines.Add("卸载后 W:\\ 消失 = " + !Directory.Exists("W:\\"));
            }
        }
        catch (Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
                lines.Add("EXCEPTION: " + e.GetType().Name + ": " + e.Message);
        }
        lines.Insert(0, ok ? "FSPTEST_OK" : "FSPTEST_FAIL");
        File.WriteAllLines(Path.Combine(Paths.BaseDir, "fsptest-result.txt"), lines);
        return ok ? 0 : 1;
    }

    /// <summary>最小卷：仅支持枚举根目录为空，用于 WinFsp 链路验证。</summary>
    private sealed class MinimalFs : Fsp.FileSystemBase
    {
        private readonly byte[] _sd;
        public MinimalFs()
        {
            var raw = new System.Security.AccessControl.RawSecurityDescriptor("O:BAG:BAD:P(A;OICI;FA;;;WD)");
            _sd = new byte[raw.BinaryLength];
            raw.GetBinaryForm(_sd, 0);
        }

        public override Int32 Init(Object Host0)
        {
            var host = (Fsp.FileSystemHost)Host0;
            host.SectorSize = 512;
            host.SectorsPerAllocationUnit = 128;
            host.MaxComponentLength = 255;
            host.CaseSensitiveSearch = false;
            host.CasePreservedNames = true;
            host.UnicodeOnDisk = true;
            return 0;
        }

        public override Int32 GetVolumeInfo(out Fsp.Interop.VolumeInfo VolumeInfo)
        {
            VolumeInfo = default;
            VolumeInfo.TotalSize = 1 << 20;
            VolumeInfo.FreeSize = 1 << 20;
            return 0;
        }

        public override Int32 GetSecurityByName(String FileName, out UInt32 PFileAttributes, ref Byte[] SecurityDescriptor)
        {
            PFileAttributes = (uint)System.IO.FileAttributes.Directory;
            SecurityDescriptor = _sd;
            return FileName.TrimEnd('\\').Length == 0 ? 0 : unchecked((int)0xC0000034); // 根目录存在，其余不存在
        }

        public override Int32 Open(String FileName, UInt32 CreateOptions, UInt32 GrantedAccess,
            out Object FileNode, out Object Context, out Fsp.Interop.FileInfo FileInfo, out String NormalizedName)
        {
            FileNode = Context = null!; NormalizedName = FileName; FileInfo = default;
            if (FileName.TrimEnd('\\').Length != 0) return unchecked((int)0xC0000034);
            FileNode = new object();
            FileInfo = new Fsp.Interop.FileInfo { FileAttributes = (uint)System.IO.FileAttributes.Directory };
            return 0;
        }

        public override Int32 GetFileInfo(Object FileNode, Object Context, out Fsp.Interop.FileInfo FileInfo)
        {
            FileInfo = new Fsp.Interop.FileInfo { FileAttributes = (uint)System.IO.FileAttributes.Directory };
            return 0;
        }

        public override void Cleanup(Object FileNode, Object Context, String FileName, UInt32 Flags) { }

        public override void Close(Object FileNode, Object Context) { }

        public override Boolean ReadDirectoryEntry(Object FileNode, Object Context, String Pattern,
            String Marker, ref Object Enumerator, out String FileName, out Fsp.Interop.FileInfo FileInfo)
        {
            FileName = ""; FileInfo = default;
            return false;
        }
    }

    /// <summary>用内存假 WPS 验证 WebDAV 协议层（不访问网络），结果写入 selftest-result.txt。</summary>
    private static int RunSelfTest()
    {
        var lines = new List<string>();
        var failed = 0;
        var baseDir = Paths.BaseDir;

        int Check(string name, bool ok, string extra = "")
        {
            lines.Add((ok ? "PASS " : "FAIL ") + name + (extra.Length > 0 ? "  " + extra : ""));
            return ok ? 0 : 1;
        }

        try
        {
            var fake = new FakeWpsClient();
            var tree = new DavTree(fake, 0, "");
            var port = FreePort();
            var cfg = new AppConfig { Host = "127.0.0.1", Port = port, DavUser = "u", DavPassword = "p" };
            var server = new WebDavServer(cfg, fake, tree);
            server.Start();
            var baseUrl = $"http://127.0.0.1:{port}";

            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            using var http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };
            var authBytes = Encoding.UTF8.GetBytes("u:p");
            http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));

            using (var anon = new HttpClient { BaseAddress = new Uri(baseUrl) })
            {
                var r = anon.GetAsync("/hello.txt").GetAwaiter().GetResult();
                failed += Check("unauth->401", (int)r.StatusCode == 401, ((int)r.StatusCode).ToString());
            }

            using (var req = new HttpRequestMessage(HttpMethod.Options, "/"))
            {
                var r = http.Send(req);
                failed += Check("OPTIONS->200 DAV", (int)r.StatusCode == 200 && r.Headers.Contains("DAV"),
                    ((int)r.StatusCode).ToString());
            }

            using (var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), "/") { Content = new StringContent("") })
            {
                req.Headers.Add("Depth", "1");
                var r = http.SendAsync(req).GetAwaiter().GetResult();
                var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                failed += Check("PROPFIND / ->207", (int)r.StatusCode == 207, ((int)r.StatusCode).ToString());
                failed += Check("root lists hello.txt", body.Contains("hello.txt"));
            }

            var get = http.GetAsync("/hello.txt").GetAwaiter().GetResult();
            failed += Check("GET hello.txt", (int)get.StatusCode == 200 &&
                get.Content.ReadAsStringAsync().GetAwaiter().GetResult() == "hello");

            var get2 = http.GetAsync("/sub/b.txt").GetAwaiter().GetResult();
            failed += Check("GET nested", (int)get2.StatusCode == 200 &&
                get2.Content.ReadAsStringAsync().GetAwaiter().GetResult() == "world!!");

            var put = http.PutAsync("/new.txt", new StringContent("abcdef")).GetAwaiter().GetResult();
            failed += Check("PUT new", (int)put.StatusCode is 201 or 204, ((int)put.StatusCode).ToString());
            var back = http.GetAsync("/new.txt").GetAwaiter().GetResult();
            failed += Check("GET after PUT", (int)back.StatusCode == 200 &&
                back.Content.ReadAsStringAsync().GetAwaiter().GetResult() == "abcdef");

            using (var mv = new HttpRequestMessage(new HttpMethod("MOVE"), "/new.txt"))
            {
                mv.Headers.Add("Destination", baseUrl + "/new2.txt");
                var r = http.SendAsync(mv).GetAwaiter().GetResult();
                failed += Check("MOVE rename", (int)r.StatusCode is 201 or 204, ((int)r.StatusCode).ToString());
            }
            var renamed = http.GetAsync("/new2.txt").GetAwaiter().GetResult();
            failed += Check("GET renamed", (int)renamed.StatusCode == 200 &&
                renamed.Content.ReadAsStringAsync().GetAwaiter().GetResult() == "abcdef");
            var old = http.GetAsync("/new.txt").GetAwaiter().GetResult();
            failed += Check("old gone->404", (int)old.StatusCode == 404, ((int)old.StatusCode).ToString());

            using (var mk = new HttpRequestMessage(new HttpMethod("MKCOL"), "/newdir") { Content = new StringContent("") })
            {
                var r = http.SendAsync(mk).GetAwaiter().GetResult();
                failed += Check("MKCOL->201", (int)r.StatusCode == 201, ((int)r.StatusCode).ToString());
            }

            var del = http.DeleteAsync("/hello.txt").GetAwaiter().GetResult();
            failed += Check("DELETE->204", (int)del.StatusCode == 204, ((int)del.StatusCode).ToString());
            var gone = http.GetAsync("/hello.txt").GetAwaiter().GetResult();
            failed += Check("deleted->404", (int)gone.StatusCode == 404, ((int)gone.StatusCode).ToString());

            // 墓碑回归：模拟 WPS 列表最终一致——已删文件仍被云端列出，墓碑应把它过滤掉，
            // 否则会形成"删除→失效→重列→复活→再删"死循环（Explorer 卡死、CPU 空转）。
            fake.Ghosts.Add(new FileInfoDto { GroupId = 1, ParentId = 0, Id = 4242, Name = "ghost.txt", Size = 3, Ftype = "file" });
            tree.Invalidate(1, 0);
            var ghostList = tree.ListDirAsync(1, 0).GetAwaiter().GetResult();
            failed += Check("tombstone: ghost listed (sim)", ghostList.Any(e => e.Id == 4242));
            tree.AddTombstone(4242);
            var filtered = tree.ListDirAsync(1, 0).GetAwaiter().GetResult();
            failed += Check("tombstone filters resurrected id", filtered.All(e => e.Id != 4242));
            fake.Ghosts.Clear();

            // 回归：上传 plan 的 Content-Length 必须进内容头（曾致 PUT 500 Misused header name）
            var hdrReq = new HttpRequestMessage(HttpMethod.Put, "http://127.0.0.1:9/blob");
            WpsClient.ApplyPlanHeaders(hdrReq, new JsonObject
            {
                ["Content-Length"] = "6",
                ["Content-Type"] = "application/octet-stream",
                ["x-ks3-acl"] = "0",
            }, new MemoryStream([1, 2, 3]));
            failed += Check("plan Content-* -> content headers", hdrReq.Content != null &&
                hdrReq.Content.Headers.ContentType?.MediaType == "application/octet-stream");

            server.Stop();

            // 聚合模式（root_group="*"）：根目录应并列显示个人 + 团队所有网盘
            var tree2 = new DavTree(fake, 0, "*");
            var cfg2 = new AppConfig { Host = "127.0.0.1", Port = FreePort(), DavUser = "u", DavPassword = "p" };
            var server2 = new WebDavServer(cfg2, fake, tree2);
            server2.Start();
            using var http2 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{cfg2.Port}") };
            http2.DefaultRequestHeaders.Authorization = http.DefaultRequestHeaders.Authorization;

            using (var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), "/") { Content = new StringContent("") })
            {
                req.Headers.Add("Depth", "1");
                var r = http2.SendAsync(req).GetAwaiter().GetResult();
                var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                failed += Check("aggregate root ->207", (int)r.StatusCode == 207, ((int)r.StatusCode).ToString());
                failed += Check("aggregate lists 我的云文档", body.Contains("我的云文档"));
                failed += Check("aggregate lists 团队文档", body.Contains("团队文档"));
            }

            var sub = "/" + Uri.EscapeDataString("团队文档") + "/";
            using (var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), sub) { Content = new StringContent("") })
            {
                req.Headers.Add("Depth", "1");
                var r = http2.SendAsync(req).GetAwaiter().GetResult();
                failed += Check("aggregate subdir ->207", (int)r.StatusCode == 207, ((int)r.StatusCode).ToString());
            }

            var putRoot = http2.PutAsync("/forbidden.txt", new StringContent("x")).GetAwaiter().GetResult();
            failed += Check("aggregate root PUT ->403", (int)putRoot.StatusCode == 403, ((int)putRoot.StatusCode).ToString());

            server2.Stop();

            // 多根模式回归："我的云文档+团队文档" = 一个盘里并列两个根（'+' 分隔）
            var tree3 = new DavTree(fake, 0, "我的云文档+团队文档");
            var cfg3 = new AppConfig { Host = "127.0.0.1", Port = FreePort(), DavUser = "u", DavPassword = "p" };
            var server3 = new WebDavServer(cfg3, fake, tree3);
            server3.Start();
            using var http3 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{cfg3.Port}") };
            http3.DefaultRequestHeaders.Authorization = http.DefaultRequestHeaders.Authorization;
            using (var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), "/") { Content = new StringContent("") })
            {
                req.Headers.Add("Depth", "1");
                var r = http3.SendAsync(req).GetAwaiter().GetResult();
                var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                failed += Check("multi-root ->207", (int)r.StatusCode == 207, ((int)r.StatusCode).ToString());
                failed += Check("multi-root lists both roots", body.Contains("我的云文档") && body.Contains("团队文档"));
            }
            var sub3 = "/" + Uri.EscapeDataString("我的云文档") + "/";
            using (var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), sub3) { Content = new StringContent("") })
            {
                req.Headers.Add("Depth", "1");
                var r = http3.SendAsync(req).GetAwaiter().GetResult();
                var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                failed += Check("multi-root subdir ok", (int)r.StatusCode == 207 && body.Contains("sub"), ((int)r.StatusCode).ToString());
            }
            server3.Stop();

            // WinFsp 检测在未安装驱动的机器上也不应抛异常
            var fspSafe = true;
            try { WinFspMount.Installed(); } catch { fspSafe = false; }
            failed += Check("winfsp detect safe", fspSafe);

            // WinFsp 真实挂载回归（装有驱动时）：聚合模式根目录应列出全部网盘
            if (WinFspMount.Installed())
            {
                try
                {
                    WinFspMount.EnsureNativeDll();
                    var treeF = new DavTree(fake, 0, "*");
                    var cfgF = new AppConfig { Host = "127.0.0.1", Port = 0 };
                    var queueF = new UploadQueue(fake, treeF, _ => { });
                    var hostF = new Fsp.FileSystemHost(new WpsFileSystem(cfgF, fake, treeF, queueF, _ => { }, "W:"));
                    hostF.FileSystemName = "WpsMount";
                    hostF.Prefix = "";
                    var mrc = hostF.Mount("W:");
                    failed += Check("winfsp mount(W:)", mrc == 0, mrc.ToString());
                    if (mrc == 0)
                    {
                        Thread.Sleep(1000);
                        var dirs = Directory.GetDirectories("W:\\").Select(Path.GetFileName).ToArray();
                        failed += Check("winfsp root lists 我的云文档", dirs.Contains("我的云文档"), string.Join("|", dirs));
                        failed += Check("winfsp root lists 团队文档", dirs.Contains("团队文档"));
                        var teamSub = Path.Combine("W:\\", "团队文档");
                        failed += Check("winfsp 团队文档 dir ok", Directory.Exists(teamSub));

                        // 回归：目录列表的新鲜度由 DavTree 缓存控制——缓存过期后
                        // 新一轮枚举必须重新拉取列表（网页端上传后 Explorer 按 F5 应能看到
                        // 新文件）。间隔 120ms 避开"同毫秒缓存命中"（ttl=0 时同一毫秒内
                        // now-ts<=0 仍算命中），否则第二轮枚举会吃到第一轮的缓存。
                        var myRoot = Path.Combine("W:\\", "我的云文档");
                        var before = Directory.GetDirectories(myRoot).Select(Path.GetFileName).ToArray();
                        fake.MkdirAsync(1, 0, "网页上传测试").GetAwaiter().GetResult();
                        Thread.Sleep(120);
                        var after = Directory.GetDirectories(myRoot).Select(Path.GetFileName).ToArray();
                        failed += Check("winfsp re-enumeration sees new dir",
                            after.Contains("网页上传测试") && !before.Contains("网页上传测试"),
                            string.Join("|", after));

                        // 回归：Explorer 式删除（FILE_DELETE_ON_CLOSE 打开，不经过 SetDelete，
                        // DeleteMarked 恒为 false）。修复前 Cleanup 要求 DeleteMarked 为真，
                        // 导致 Explorer 的删除被静默跳过——文件永远删不掉、无任何报错。
                        var delPath = Path.Combine("W:\\", "我的云文档", "sub", "b.txt");
                        using (var fs = new FileStream(delPath, FileMode.Open, FileAccess.Read,
                                   FileShare.ReadWrite, 4096, FileOptions.DeleteOnClose)) { }
                        Thread.Sleep(800);
                        failed += Check("winfsp DELETE_ON_CLOSE delete", !File.Exists(delPath));
                        hostF.Dispose();
                        Thread.Sleep(600);
                        failed += Check("winfsp unmounted", !Directory.Exists("W:\\"));
                    }
                }
                catch (Exception ex)
                {
                    failed += Check("winfsp real-mount regression", false, ex.GetType().Name + ": " + ex.Message);
                }
            }
            lines.Add(failed == 0 ? "\n结果：全部通过" : $"\n结果：{failed} 项失败");
            File.WriteAllLines(Path.Combine(baseDir, "selftest-result.txt"), lines);
            return failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            lines.Add("EXCEPTION: " + ex);
            File.WriteAllLines(Path.Combine(baseDir, "selftest-result.txt"), lines);
            return 2;
        }
    }
}
