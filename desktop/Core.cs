using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace WpsMount;

public static class Paths
{
    private static string? _dataDir;

    /// <summary>
    /// 可写数据目录（config.toml / log.txt 存放处）。
    /// exe 目录存在 config.toml 且可写 → 沿用（绿色版行为不变）；
    /// 否则（如安装到 Program Files 后普通用户运行，无写权限）→ %APPDATA%\WpsMount，
    /// 并把 exe 目录的旧 config.toml 迁移过来，登录态不丢。
    /// </summary>
    public static string DataDir
    {
        get
        {
            if (_dataDir != null) return _dataDir;
            var exeDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var exeCfg = Path.Combine(exeDir, "config.toml");
            if (CanWrite(exeDir))
            {
                _dataDir = exeDir;
                return _dataDir;
            }
            var appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WpsMount");
            try
            {
                Directory.CreateDirectory(appData);
                // 迁移旧配置（含 Cookie/挂载清单），只拷贝不删除（exe 目录可能被别的角色使用）
                if (File.Exists(exeCfg) && !File.Exists(Path.Combine(appData, "config.toml")))
                    File.Copy(exeCfg, Path.Combine(appData, "config.toml"));
            }
            catch { appData = Path.GetTempPath(); }
            _dataDir = appData;
            return _dataDir;
        }
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".wpsmount-write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    public static string BaseDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    public static string ConfigFile => Path.Combine(DataDir, "config.toml");
    public static string LogFile => Path.Combine(DataDir, "log.txt");
}

public sealed class AppConfig
{
    public const string DefaultPassword = "change-me-please";

    public const string DefaultUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    public string Cookie = "";
    public string UserAgent = DefaultUa;
    public string Mode = "business";
    public long CompanyId;

    public string Host = "127.0.0.1";
    public int Port = 8705;
    public int Threads = 16;

    public string DavUser = "wps";
    public string DavPassword = "";

    public int CacheTtl = 20;
    public int HttpTimeout = 60;

    public string RootGroup = "";
    public string Drive = "Z:";

    /// <summary>挂载模式：auto（检测 WinFsp，缺则回退）/ winfsp（本地磁盘）/ webdav（网络盘）</summary>
    public string FsMode = "auto";

    /// <summary>团队/知识库聚合盘的盘符（WinFsp 模式下与 Drive 并存）</summary>
    public string DriveTeam = "Y:";

    /// <summary>上行限速（MB/s），0 = 不限速</summary>
    public double UploadSpeedMB = 0;

    /// <summary>下行限速（MB/s），0 = 不限速</summary>
    public double DownloadSpeedMB = 0;

    /// <summary>下载流"无数据"判定时长（秒）：超过即断开报错，防止 CDN 停滞永久卡死读线程</summary>
    public int DownloadStallSec = 30;

    /// <summary>后台删除超时（秒）：大目录递归删除的时间上限，超时放弃并记日志</summary>
    public int DeleteTimeoutSec = 300;

    /// <summary>挂载清单：分号分隔的"根=盘符"对，根可为组名或"组名/子目录"（如 2026电信大家庭/8班）；空 = 默认双盘</summary>
    public string Mounts = "";

    /// <summary>缓存存放目录（上传暂存 + 回收站）；空 = 系统临时目录</summary>
    public string CacheDir = "";

    /// <summary>界面语言（zh/en）</summary>
    public string Language = "zh";

    /// <summary>关闭按钮行为：tray = 最小化到托盘（默认），exit = 直接退出</summary>
    public string CloseAction = "tray";

    /// <summary>关闭提示已展示过（首次点 ✕ 弹提示，之后按设置走）</summary>
    public bool CloseHintShown;

    /// <summary>缓存根目录（确保存在）：配置了 cache_dir 用之，否则系统临时目录。</summary>
    public string CacheRoot
    {
        get
        {
            var root = string.IsNullOrWhiteSpace(CacheDir) ? Path.GetTempPath() : CacheDir.Trim();
            try { Directory.CreateDirectory(root); } catch { }
            return root;
        }
    }

    /// <summary>解析挂载清单（"名称|根=盘符"以分号分隔，名称可省略），返回 (名称, 根, 盘符) 列表</summary>
    public List<(string Label, string Root, string Drive)> MountList()
    {
        var list = new List<(string, string, string)>();
        foreach (var seg0 in (Mounts ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var seg = seg0.Trim();
            var label = "";
            var bar = seg.IndexOf('|');
            if (bar >= 0) { label = seg[..bar].Trim(); seg = seg[(bar + 1)..].Trim(); }
            var eq = seg.IndexOf('=');
            if (eq <= 0) continue;
            var root = seg[..eq].Trim();
            var drive = seg[(eq + 1)..].Trim();
            if (root.Length > 0 && drive.Length >= 2) list.Add((label, root, drive));
        }
        return list;
    }

    public string Url => $"http://{Host}:{Port}/";

    public static string Template =>
        """
        # WPS 网盘挂载 —— 配置文件（首次运行自动生成，请按需填写）
        [server]
        host = "127.0.0.1"
        port = 8705
        num_threads = 16

        [webdav]
        username = "wps"
        password = "change-me-please"

        [auth]
        mode = "business"
        cookie = ""
        user_agent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36"
        company_id = 0

        [behavior]
        cache_ttl = 20
        http_timeout = 60
        upload_speed_mb = 0
        download_speed_mb = 0
        download_stall_sec = 30
        delete_timeout_sec = 300
        cache_dir = ""
        language = "zh"
        close_action = "tray"
        close_hint_shown = false

        [mount]
        root_group = ""
        drive = "Z:"
        drive_team = "Y:"
        fs_mode = "auto"
        mounts = ""
        """;

    public static AppConfig Load(string path, bool create = true)
    {
        if (!File.Exists(path))
        {
            if (!create) throw new FileNotFoundException(path);
            File.WriteAllText(path, Template, new UTF8Encoding(false));
        }
        var raw = File.ReadAllBytes(path);
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            raw = raw[3..]; // 兼容记事本另存的 UTF-8 BOM
        var text = Encoding.UTF8.GetString(raw);

        var cfg = new AppConfig();
        var section = "";
        foreach (var line0 in text.Split('\n'))
        {
            var line = line0.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith('[')) { section = line.Trim('[', ']').Trim(); continue; }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (val.Length >= 2 && val.StartsWith('"') && val.EndsWith('"')) val = val[1..^1];

            switch (section)
            {
                case "auth":
                    if (key == "cookie") cfg.Cookie = val;
                    else if (key == "user_agent") cfg.UserAgent = val;
                    else if (key == "mode") cfg.Mode = val;
                    else if (key == "company_id") cfg.CompanyId = ToLong(val);
                    break;
                case "server":
                    if (key == "host") cfg.Host = val;
                    else if (key == "port") cfg.Port = (int)ToLong(val, cfg.Port);
                    else if (key == "num_threads") cfg.Threads = (int)ToLong(val, cfg.Threads);
                    break;
                case "webdav":
                    if (key == "username") cfg.DavUser = val;
                    else if (key == "password") cfg.DavPassword = val;
                    break;
                case "behavior":
                    if (key == "cache_ttl") cfg.CacheTtl = (int)ToLong(val, cfg.CacheTtl);
                    else if (key == "http_timeout") cfg.HttpTimeout = (int)ToLong(val, cfg.HttpTimeout);
                    else if (key == "upload_speed_mb") cfg.UploadSpeedMB = ToDouble(val);
                    else if (key == "download_speed_mb") cfg.DownloadSpeedMB = ToDouble(val);
                    else if (key == "download_stall_sec") cfg.DownloadStallSec = (int)ToLong(val, cfg.DownloadStallSec);
                    else if (key == "delete_timeout_sec") cfg.DeleteTimeoutSec = (int)ToLong(val, cfg.DeleteTimeoutSec);
                    else if (key == "cache_dir") cfg.CacheDir = val;
                    else if (key == "language") cfg.Language = val == "en" ? "en" : "zh";
                    else if (key == "close_action") cfg.CloseAction = val == "exit" ? "exit" : "tray";
                    else if (key == "close_hint_shown") cfg.CloseHintShown = val == "true";
                    break;
                case "mount":
                    if (key == "root_group") cfg.RootGroup = val;
                    else if (key == "drive") cfg.Drive = val;
                    else if (key == "drive_team") cfg.DriveTeam = val;
                    else if (key == "fs_mode") cfg.FsMode = val.Trim().ToLowerInvariant();
                    else if (key == "mounts") cfg.Mounts = val;
                    break;
            }
        }
        return cfg;
    }

    private static long ToLong(string s, long def = 0)
        => long.TryParse(s.Trim(), out var v) ? v : def;

    private static double ToDouble(string s, double def = 0)
        => double.TryParse(s.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : def;
}

public static class ConfigStore
{
    public static string EscapeToml(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string ReplaceKey(string text, string key, string valueLine, string? section = null)
    {
        var pat = new Regex(@"(?m)^\s*" + Regex.Escape(key) + @"\s*=.*$");
        if (pat.IsMatch(text)) return pat.Replace(text, _ => valueLine, 1);
        if (section != null)
        {
            var anchor = new Regex(@"(?m)^\s*\[" + Regex.Escape(section) + @"\]\s*$");
            var m = anchor.Match(text);
            if (m.Success) return text.Insert(m.Index + m.Length, "\n" + valueLine);
            return text.TrimEnd() + "\n\n[" + section + "]\n" + valueLine + "\n";
        }
        return text + "\n" + valueLine + "\n";
    }

    private static string ReadAll(string path)
    {
        var raw = File.ReadAllBytes(path);
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF) raw = raw[3..];
        return Encoding.UTF8.GetString(raw);
    }

    private static void WriteAll(string path, string text)
        => File.WriteAllText(path, text, new UTF8Encoding(false));

    public static void SaveAuth(string path, string? cookie, string? userAgent, long? companyId)
    {
        var text = ReadAll(path);
        if (cookie != null) text = ReplaceKey(text, "cookie", "cookie = " + EscapeToml(cookie), "auth");
        if (userAgent != null) text = ReplaceKey(text, "user_agent", "user_agent = " + EscapeToml(userAgent), "auth");
        if (companyId != null) text = ReplaceKey(text, "company_id", $"company_id = {companyId.Value}", "auth");
        WriteAll(path, text);
    }

    public static void SaveDavPassword(string path, string password)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "password", "password = " + EscapeToml(password), "webdav");
        WriteAll(path, text);
    }

    public static void SaveRootGroup(string path, string rootGroup)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "root_group", "root_group = " + EscapeToml(rootGroup), "mount");
        WriteAll(path, text);
    }

    /// <summary>保存防卡死/缓存参数（目录缓存秒数、下载停滞超时、后台删除超时）</summary>
    public static void SaveBehavior(string path, int cacheTtl, int stallSec, int deleteTimeoutSec)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "cache_ttl", $"cache_ttl = {cacheTtl}", "behavior");
        text = ReplaceKey(text, "download_stall_sec", $"download_stall_sec = {stallSec}", "behavior");
        text = ReplaceKey(text, "delete_timeout_sec", $"delete_timeout_sec = {deleteTimeoutSec}", "behavior");
        WriteAll(path, text);
    }

    /// <summary>保存挂载清单（分号分隔的"根=盘符"对）</summary>
    public static void SaveMounts(string path, string mounts)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "mounts", "mounts = " + EscapeToml(mounts), "mount");
        WriteAll(path, text);
    }

    /// <summary>保存缓存存放目录（空 = 系统临时目录）</summary>
    public static void SaveCacheDir(string path, string cacheDir)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "cache_dir", "cache_dir = " + EscapeToml(cacheDir), "behavior");
        WriteAll(path, text);
    }

    /// <summary>保存界面语言（zh/en）</summary>
    public static void SaveLanguage(string path, string code)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "language", "language = " + EscapeToml(code == "en" ? "en" : "zh"), "behavior");
        WriteAll(path, text);
    }

    /// <summary>保存关闭按钮行为（tray/exit）</summary>
    public static void SaveCloseAction(string path, string action)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "close_action", "close_action = " + EscapeToml(action == "exit" ? "exit" : "tray"), "behavior");
        WriteAll(path, text);
    }

    /// <summary>保存“关闭提示已展示”标记</summary>
    public static void SaveCloseHintShown(string path, bool shown)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "close_hint_shown", "close_hint_shown = " + (shown ? "true" : "false"), "behavior");
        WriteAll(path, text);
    }

    public static void SaveDrive(string path, string drive)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "drive", "drive = " + EscapeToml(drive), "mount");
        WriteAll(path, text);
    }

    public static void SaveDriveTeam(string path, string drive)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "drive_team", "drive_team = " + EscapeToml(drive), "mount");
        WriteAll(path, text);
    }

    public static void SaveSpeeds(string path, double uploadMB, double downloadMB)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "upload_speed_mb", "upload_speed_mb = " + uploadMB.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), "behavior");
        text = ReplaceKey(text, "download_speed_mb", "download_speed_mb = " + downloadMB.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), "behavior");
        WriteAll(path, text);
    }

    public static void SaveFsMode(string path, string fsMode)
    {
        var text = ReadAll(path);
        text = ReplaceKey(text, "fs_mode", "fs_mode = " + EscapeToml(fsMode), "mount");
        WriteAll(path, text);
    }
}

public static class MountHelper
{
    public static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using var p = Process.Start(psi);
        p?.WaitForExit(15000);
    }

    private static (int Code, string Output) RunCapture(string file, string[] args)
    {
        var psi = new ProcessStartInfo(file);
        foreach (var a in args) psi.ArgumentList.Add(a); // 官方参数列表，自动转义
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.GetEncoding("GB18030");
        psi.StandardErrorEncoding = Encoding.GetEncoding("GB18030");
        psi.CreateNoWindow = true;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, (stdout + " " + stderr).Trim());
    }

    /// <summary>检测本地 WebDAV 服务端口是否可达。</summary>
    public static bool IsPortOpen(string host, int port, int timeoutMs = 1500)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var ar = client.BeginConnect(host, port, null, null);
            return ar.AsyncWaitHandle.WaitOne(timeoutMs) && client.Connected;
        }
        catch { return false; }
    }

    /// <summary>Windows 官方方式挂载：普通用户可直接挂；启用 WebClient 服务才需要管理员。</summary>
    public static (bool Ok, string Msg) MountDrive(AppConfig cfg, string drive = "Z:")
    {
        var isAdmin = IsAdmin();
        if (!IsPortOpen(cfg.Host, cfg.Port))
            return (false, $"本地 WebDAV 服务未启动（{cfg.Host}:{cfg.Port} 无法连接），请先在主页点【启动服务】");

        if (isAdmin)
        {
            const string reg = "HKLM\\SYSTEM\\CurrentControlSet\\Services\\WebClient\\Parameters";
            Run("reg", "add", reg, "/v", "BasicAuthLevel", "/t", "REG_DWORD", "/d", "2", "/f");
            Run("reg", "add", reg, "/v", "FileSizeLimitInBytes", "/t", "REG_DWORD", "/d", "4294967295", "/f");
            Run("sc", "config", "WebClient", "start=", "auto");
            Run("sc", "stop", "WebClient");
            Run("sc", "start", "WebClient");
            Thread.Sleep(2000);
        }

        // 尝试 1：WebDAV http URL 形式（密码为空时不传密码参数）
        var args1 = BuildNetUseArgs(drive, cfg.Url, cfg);
        Run("net", "use", drive, "/delete", "/y");
        var (rc, output) = RunCapture("net", args1);
        if (rc == 0) return (true, $"已挂载为 {drive} 盘（持久映射，开机自动重连）");
        var attempts = $"http URL 形式（{Masked(args1, cfg)}）-> 退出码 {rc}：{Trunc(output, 100)}；";

        // 尝试 2：WebDAV UNC 形式（\\host@port\DavWWWRoot）
        var unc = $"\\\\{cfg.Host}@{cfg.Port}\\DavWWWRoot";
        var args2 = BuildNetUseArgs(drive, unc, cfg);
        (rc, output) = RunCapture("net", args2);
        if (rc == 0) return (true, $"已挂载为 {drive} 盘（持久映射，开机自动重连）");
        attempts += $"UNC 形式（{Masked(args2, cfg)}）-> 退出码 {rc}：{Trunc(output, 100)}；";

        // 尝试 3：Windows 官方 WNetAddConnection2
        var nr = new NETRESOURCE { dwType = 1, lpLocalName = drive, lpRemoteName = unc };
        var wrc = WNetAddConnection2(ref nr, cfg.DavPassword, cfg.DavUser, 0);
        if (wrc == 0) return (true, $"已挂载为 {drive} 盘（持久映射，开机自动重连）");
        attempts += $"WNet API -> 错误码 {wrc}";

        var friendly = wrc switch
        {
            5 => "拒绝访问（权限不足）",
            53 => "网络路径不可达（WebClient 服务可能未启用）",
            67 => "网络名称找不到（检查地址/端口）",
            86 => "密码错误",
            1200 => "设备名格式无效",
            1326 => "用户名或密码错误",
            1219 => "该盘符已被其他连接占用，请先断开",
            _ => new Win32Exception(wrc).Message,
        };
        var hint = isAdmin ? "" : "。提示：若因 WebClient 服务未启用导致失败，请以管理员身份运行本程序后重试";
        return (false, $"挂载失败（{attempts}）：{friendly}{hint}");
    }

    public static (bool Ok, string Msg) UnmountDrive(string drive = "Z:")
    {
        var rc = WNetCancelConnection2(drive, 0, true);
        return rc == 0 || rc == 2250
            ? (true, $"已断开 {drive} 盘")
            : (false, $"断开失败（错误码 {rc}）：{new Win32Exception(rc).Message}");
    }

    private static string[] BuildNetUseArgs(string drive, string remote, AppConfig cfg)
    {
        // drive 已是 "Z:" 形式（含冒号），不要再拼一个冒号
        var dev = drive.EndsWith(':') ? drive : drive + ":";
        var list = new List<string> { "use", dev, remote };
        // 密码为空时不传密码参数（避免 net use 语法错误）
        if (!string.IsNullOrEmpty(cfg.DavPassword)) list.Add(cfg.DavPassword);
        list.Add("/user:" + cfg.DavUser);
        list.Add("/persistent:yes");
        return list.ToArray();
    }

    private static string Masked(string[] args, AppConfig cfg)
        => string.Join(' ', args.Select(a =>
            !string.IsNullOrEmpty(cfg.DavPassword) && a == cfg.DavPassword ? "****" : a));

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    [DllImport("mpr.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NETRESOURCE netResource, string? password, string? username, int flags);

    [DllImport("mpr.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }
}

public static class Autostart
{
    public static string StartupDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Start Menu", "Programs", "Startup");

    private static string VbsPath => Path.Combine(StartupDir, "WpsMountAutoStart.vbs");
    private static string LnkPath => Path.Combine(StartupDir, "WpsMountAutostart.lnk");

    /// <summary>是否已开启自启（新 .lnk 或旧 .vbs 任一存在）。</summary>
    public static bool IsInstalled => File.Exists(LnkPath) || File.Exists(VbsPath);

    private static string ExePath =>
        Environment.ProcessPath ?? Path.Combine(Paths.BaseDir, "WpsMount.exe");

    /// <summary>用 WScript.Shell COM 创建快捷方式（反射调用，无需引用 COM 包装程序集）。</summary>
    private static void CreateLnk(string lnkPath, string exe, string arguments, string workDir)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
        var shell = Activator.CreateInstance(shellType)!;
        var lnk = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod,
            null, shell, new object[] { lnkPath })!;
        var t = lnk.GetType();
        t.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { exe });
        t.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { arguments });
        t.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { workDir });
        t.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, lnk, null);
    }

    /// <summary>读取快捷方式 TargetPath（读失败返回 ""）。</summary>
    private static string ReadLnkTarget(string lnkPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
            var shell = Activator.CreateInstance(shellType)!;
            var lnk = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod,
                null, shell, new object[] { lnkPath })!;
            return (string)lnk.GetType().InvokeMember("TargetPath",
                System.Reflection.BindingFlags.GetProperty, null, lnk, null)!;
        }
        catch { return ""; }
    }

    /// <summary>开启开机自启：Startup 直接放 .lnk（Shell 启动，无 wscript 中间进程）。</summary>
    public static string Install()
    {
        Directory.CreateDirectory(StartupDir);
        CreateLnk(LnkPath, ExePath, "autostart", Paths.BaseDir);
        RemoveLegacyVbs();
        return LnkPath;
    }

    /// <summary>启动迁移/自愈：旧 .vbs → 直接 .lnk（开机高峰 wscript + AMSI 脚本扫描会拖慢启动数分钟）；
    /// .lnk 目标 exe 变化 → 重写。返回是否发生了重写。</summary>
    public static bool RepairIfStale()
    {
        try
        {
            var changed = false;
            if (File.Exists(VbsPath)) { Install(); changed = true; }   // 迁移（Install 内会删 VBS）
            if (File.Exists(LnkPath) &&
                !string.Equals(ReadLnkTarget(LnkPath), ExePath, StringComparison.OrdinalIgnoreCase))
            {
                Install();
                changed = true;
            }
            return changed;
        }
        catch { return false; }
    }

    private static void RemoveLegacyVbs()
    {
        try { if (File.Exists(VbsPath)) File.Delete(VbsPath); } catch { }
    }

    public static bool Uninstall()
    {
        var removed = false;
        try { if (File.Exists(LnkPath)) { File.Delete(LnkPath); removed = true; } } catch { }
        RemoveLegacyVbs();
        return removed;
    }
}
