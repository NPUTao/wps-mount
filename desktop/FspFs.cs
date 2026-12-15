using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using Fsp.Interop;
using FileInfo = Fsp.Interop.FileInfo;

namespace WpsMount;

/// <summary>WinFsp 本地磁盘模式的挂载入口与驱动检测。</summary>
public static class WinFspMount
{
    private static readonly string[] DllPaths =
    [
        @"C:\Program Files (x86)\WinFsp\bin\winfsp-x64.dll",  // WinFsp 2022+（连字符命名）
        @"C:\Program Files (x86)\WinFsp\bin\winfsp_x64.dll",  // 旧版（下划线命名）
        @"C:\Program Files\WinFsp\bin\winfsp-x64.dll",
        @"C:\Program Files\WinFsp\bin\winfsp_x64.dll",
    ];

    private static readonly string[] ServiceKeys =
    [
        @"SYSTEM\CurrentControlSet\Services\WinFsp.Launcher",
        @"SYSTEM\CurrentControlSet\Services\WinFsp.Drv",
    ];

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpFileName);

    private static bool _nativeLoaded;

    /// <summary>
    /// 用绝对路径把 winfsp-x64.dll 预加载进进程。
    /// 必须先做：WinFsp 安装目录不在 PATH，单文件发布下 P/Invoke 按名称解析会失败
    /// （表现为 Api 类型初始化器异常）。预加载后，后续按名的解析直接命中已加载模块。
    /// 返回描述（诊断用）。
    /// </summary>
    public static string EnsureNativeDll()
    {
        if (_nativeLoaded) return "already loaded";
        _nativeLoaded = true;
        foreach (var path in DllPaths)
            if (File.Exists(path))
            {
                var h = LoadLibraryW(path);
                if (h != IntPtr.Zero) return "loaded: " + path;
                return "LoadLibrary 失败 path=" + path + " err=" + Marshal.GetLastWin32Error();
            }
        try
        {
            var sxs = @"C:\Program Files (x86)\WinFsp\SxS";
            if (Directory.Exists(sxs))
                foreach (var dir in Directory.GetDirectories(sxs, "sxs.*"))
                {
                    var bin = Path.Combine(dir, "bin");
                    var dll = Path.Combine(bin, "winfsp-x64.dll");
                    if (File.Exists(dll))
                    {
                        var h = LoadLibraryW(dll);
                        if (h != IntPtr.Zero) return "loaded(sxs): " + dll;
                        return "LoadLibrary 失败(sxs) err=" + Marshal.GetLastWin32Error();
                    }
                }
        }
        catch (Exception ex) { return "sxs 扫描异常：" + ex.Message; }
        return "未找到 winfsp-x64.dll";
    }

    /// <summary>WinFsp 驱动是否已安装（DLL 或服务注册任一命中；兼容新旧命名与 SxS 布局）。</summary>
    public static bool Installed()
    {
        try
        {
            if (DllPaths.Any(File.Exists)) return true;
            if (ServiceKeys.Any(k => Microsoft.Win32.Registry.LocalMachine.OpenSubKey(k) != null)) return true;
            // 兜底：卸载信息里的 WinFsp 条目
            var uninst = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            foreach (var root in new[] { uninst, uninst.Replace("SOFTWARE\\", "SOFTWARE\\WOW6432Node\\") })
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(root.Replace("HKLM\\", ""));
                if (key == null) continue;
                foreach (var sub in key.GetSubKeyNames())
                    using (var sk = key.OpenSubKey(sub))
                        if (sk?.GetValue("DisplayName") is string dn && dn.StartsWith("WinFsp", StringComparison.OrdinalIgnoreCase))
                            return true;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>挂载云端为本地磁盘卷；返回 null 表示失败（msg 说明原因）。</summary>
    internal static FileSystemHost? TryMount(AppConfig cfg, IWpsClient client, DavTree tree,
        UploadQueue queue, string drive, Action<string> log, out string msg, string label = "")
    {
        msg = "";
        try
        {
            EnsureNativeDll();
            var mp = drive.EndsWith(':') ? drive : drive + ":";
            var fs = new WpsFileSystem(cfg, client, tree, queue, log, mp, label);
            var host = new FileSystemHost(fs);
            host.FileSystemName = "WpsMount";
            host.Prefix = ""; // 空 = 本地磁盘卷（.Disk）
            // 内核级调试日志：记录每个 IO 操作与 NTSTATUS，定位"操作未到达用户态回调"类问题
            try
            {
                // 用可写目录（安装到 Program Files 时 exe 目录只读）
                Fsp.FileSystemHost.SetDebugLogFile(Path.Combine(Paths.DataDir, "winfsp-debug.log"));
            }
            catch { }
            var pre = host.Preflight(mp);
            if (pre != 0) { msg = "WinFsp 预检失败（NTSTATUS 0x" + pre.ToString("X8") + "）"; return null; }
            // 线程数 16：Explorer 并发属性查询/预览/缩略图时不再排队（默认线程少导致"延迟大"）
            var rc = host.MountEx(mp, 16, null, false, unchecked((uint)-1));
            if (rc != 0) { msg = "WinFsp 挂载失败（NTSTATUS 0x" + rc.ToString("X8") + "）"; return null; }

            // 挂载后验证卷身份：区分"真正的 WinFsp 本地盘"与 RaiDrive 等残留网络映射
            try
            {
                var di = new DriveInfo(mp.EndsWith(':') ? mp : mp + ":");
                log($"卷诊断：驱动器类型={di.DriveType}，文件系统={di.DriveFormat}，卷标=\"{di.VolumeLabel}\"");
                if (di.DriveType == DriveType.Fixed)
                    log("✅ 已作为本地磁盘挂载（若此电脑里图标未刷新，按 F5 或重启资源管理器即可）");
                else
                    log("⚠ 该盘符仍被识别为网络驱动器——很可能有 RaiDrive（\"WPS Cloude\"）等残留映射，请先删除 RaiDrive 里的连接再重新挂载");
            }
            catch { }
            return host;
        }
        catch (Exception ex)
        {
            var inner = ex.InnerException != null ? ex.InnerException.Message + " ← " + ex.Message : ex.Message;
            msg = "WinFsp 初始化失败：" + inner + "（请确认已安装 WinFsp 驱动）";
            return null;
        }
    }
}

/// <summary>WinFsp 打开的文件/目录句柄。</summary>
internal sealed class WpsNode
{
    public string Path = "";
    public string Name = "";
    public bool IsDir;
    public bool IsVirtualRoot;
    public bool IsRecycled;      // 位于回收站（$RECYCLE.BIN）中，操作走本地暂存目录
    public string LocalPath = ""; // IsRecycled 时对应的本地真实路径
    public readonly object ReadSync = new object(); // 下载流不可并发读
    public readonly object WriteSync = new object(); // 本地暂存写入串行化：下载器多线程/多句柄并发写同一文件
    public int OpenCount;            // 打开该节点的句柄数：最后一个句柄 Cleanup 时才提交上传/删除
    public long GroupId, FileId, ParentId, Size;
    public long Mtime, Ctime;

    // 写缓冲：新文件/覆盖先落本地暂存，Cleanup 时走后台上传队列
    public FileStream? TmpWrite;
    public string TmpPath = "";
    public bool Dirty;
    public long? OverwriteFileId;
    public bool DeleteMarked;

    // 预读缓冲：一次 Range 请求拉一大块（大文件 16MB、小文件整读），
    // 顺序读与小范围拖动（视频播放器）大多直接命中内存，不再每 1MB 发一次请求
    public byte[]? Buf;
    public long BufStart;          // Buf[0] 对应的文件偏移
    public int BufLen;             // 实际填充的字节数
    public long BufFileId = -1;

    // 流水线预取：顺序读当前块过半时后台拉下一块，缓冲耗尽零等待切换（消除块间速度归零）
    public byte[]? BufNext;
    public long BufNextStart;
    public int BufNextLen;
    public long BufNextFileId = -1;
    public int BufNextReady;       // 0=预取中/无 1=就绪（Interlocked）
}

/// <summary>把 WPS 云端映射为 WinFsp 文件系统（本地磁盘体验）。</summary>
internal sealed class WpsFileSystem : FileSystemBase
{
    private const int STATUS_END_OF_FILE = unchecked((int)0xC0000011);
    private const int STATUS_OBJECT_NAME_NOT_FOUND = unchecked((int)0xC0000034);
    private const int STATUS_OBJECT_NAME_COLLISION = unchecked((int)0xC0000035);
    private const int STATUS_ACCESS_DENIED = unchecked((int)0xC0000022);
    private const int STATUS_INVALID_PARAMETER = unchecked((int)0xC000000D);
    private const int STATUS_DATA_ERROR = unchecked((int)0xC000003E);   // {Data Error}——网络/云端异常时的可重试错误
    private const int STATUS_NOT_A_DIRECTORY = unchecked((int)0xC0000103);
    private const int STATUS_IO_TIMEOUT = unchecked((int)0xC00000B5);

    /// <summary>下载流长时间无数据（CDN 停滞）——与普通读取失败区分，向上返回 IO 超时。</summary>
    private sealed class DownloadStallException(string message) : Exception(message);

    private static string FmtSize(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):F2} GB"
        : b >= 1 << 20 ? $"{b / (double)(1 << 20):F1} MB"
        : b >= 1 << 10 ? $"{b / (double)(1 << 10):F0} KB" : $"{b} B";

    private readonly AppConfig _cfg;
    private readonly IWpsClient _client;
    private readonly DavTree _tree;
    private readonly UploadQueue _queue;
    private readonly SpeedLimiter _down;
    private readonly Action<string> _log;
    private readonly string _drive;
    private readonly string _label;
    private readonly byte[] _sd;
    private long _idSeq;

    // 同一路径共享一个节点（同一 tmp 数据流）：本地磁盘语义。
    // 第三方下载器（QQ/奶牛快传等）分段并行下载会对同一文件开多个句柄写不同区段，
    // 之前每个句柄独立 WpsNode + 独立 tmp 文件 → 各写各的、Cleanup 各传各的，内容互相覆盖损坏。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WpsNode> _openByPath =
        new(StringComparer.OrdinalIgnoreCase);

    private string NewTmpPath() => Path.Combine(_cfg.CacheRoot, "wpsmount-" + Guid.NewGuid().ToString("N") + ".tmp");

    /// <summary>注册存活节点：已有则复用（引用计数 +1），没有则登记新建的（初始计数 1）。
    /// fresh 只允许是无资源的壳（未开 tmp 流），竞态失败时直接丢弃。</summary>
    private WpsNode RegisterOrReuse(string p, WpsNode fresh)
    {
        if (_openByPath.TryAdd(p, fresh))
        {
            fresh.OpenCount = 1;
            return fresh;
        }
        var live = _openByPath.GetOrAdd(p, fresh)!;
        Interlocked.Increment(ref live.OpenCount);
        return live;
    }

    /// <summary>把云端文件内容下载进本地 tmp（原地修改已有文件 / SetEndOfFile 前物化）。</summary>
    private void MaterializeToTmp(WpsNode node)
    {
        using var fs = new FileStream(node.TmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
        var size = node.Size;
        if (size <= 0) return;
        var buf = new byte[Math.Min(size, 1L << 20)];
        long offset = 0;
        while (offset < size)
        {
            var filled = DownloadChunk(node, offset, buf);
            if (filled <= 0) throw new WpsException("物化云端内容失败（下载无数据，offset=" + offset + "）");
            fs.Write(buf, 0, filled);
            offset += filled;
        }
    }

    public WpsFileSystem(AppConfig cfg, IWpsClient client, DavTree tree,
        UploadQueue queue, Action<string> log, string drive, string label = "")
    {
        _cfg = cfg;
        _client = client;
        _tree = tree;
        _queue = queue;
        _down = SpeedLimits.Download;
        _log = log;
        _drive = (drive ?? "Z").TrimEnd(':');
        _label = string.IsNullOrWhiteSpace(label) ? "" : label;
        // Everyone 完全控制 + ALL APPLICATION PACKAGES（UWP 应用如 Windows 照片才能访问 winfsp 卷）
        var raw = new RawSecurityDescriptor("O:BAG:BAD:P(A;OICI;FA;;;WD)(A;OICI;FA;;;AC)");
        _sd = new byte[raw.BinaryLength];
        raw.GetBinaryForm(_sd, 0);
        // 后台刷新企业配额（真实容量显示），启动即取一次，之后每 10 分钟
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await _client.RefreshQuotaAsync();
                    var (t, u) = _client.GetQuotaSnapshot();
                    _log(t > 0
                        ? $"✅ 容量已刷新：总 {(t / 1024.0 / 1024.0 / 1024.0):F2} GB，已用 {(u / 1024.0 / 1024.0 / 1024.0):F2} GB"
                        : "⚠ 配额接口未返回有效数据（容量显示为 PB 兜底值）");
                }
                catch (Exception ex) { _log("⚠ 配额获取失败：" + ex.Message); }
                await Task.Delay(TimeSpan.FromMinutes(10));
            }
        });
    }

    // ---------------- helpers ----------------

    private static bool IsRecyclePath(string p) => p.Contains("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase);

    /// <summary>winfsp 回收站路径 → 本地暂存真实路径（%TEMP%\wpsmount-recycle\<盘符>\...）。</summary>
    private string RecycleLocalPath(string p)
    {
        var idx = p.IndexOf("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase);
        var rel = idx >= 0 ? p[(idx + "$RECYCLE.BIN".Length)..] : p;
        rel = rel.TrimStart('/', '\\');
        return Path.Combine(_cfg.CacheRoot, "wpsmount-recycle", _drive,
            rel.Length == 0 ? "." : rel.Replace('/', Path.DirectorySeparatorChar));
    }

    private WpsNode NewRecycledNode(string p)
    {
        var lp = RecycleLocalPath(p);
        var isDir = Directory.Exists(lp);
        long mtime = 0;
        if (!isDir && File.Exists(lp))
            mtime = (long)new System.IO.FileInfo(lp).LastWriteTimeUtc.Subtract(DateTime.UnixEpoch).TotalSeconds;
        return new WpsNode
        {
            Path = p, IsDir = isDir, IsRecycled = true, LocalPath = lp, Name = NameOf(p),
            Size = isDir || !File.Exists(lp) ? 0 : new System.IO.FileInfo(lp).Length,
            Mtime = mtime,
        };
    }

    private FileInfo RecycledFi(WpsNode node)
    {
        var isDir = node.IsDir;
        var sysFi = new System.IO.FileInfo(node.LocalPath);
        var exists = isDir ? Directory.Exists(node.LocalPath) : sysFi.Exists;
        ulong ft = sysFi.Exists ? (ulong)sysFi.LastWriteTimeUtc.ToFileTimeUtc() : (ulong)DateTime.UtcNow.ToFileTimeUtc();
        return new FileInfo
        {
            FileAttributes = (uint)(isDir ? FileAttributes.Directory : FileAttributes.Normal),
            FileSize = !isDir && sysFi.Exists ? (ulong)sysFi.Length : 0UL,
            LastWriteTime = ft,
            LastAccessTime = ft,
            IndexNumber = (ulong)Interlocked.Increment(ref _idSeq),
        };
    }

    private static string Norm(string path)
    {
        var p = path.Replace('/', '\\').TrimEnd('\\');
        if (p.Length == 0) return "/";
        return "/" + p.TrimStart('\\').Replace('\\', '/');
    }

    private static ulong UnixToWin(long unixSec) =>
        unixSec <= 0 ? 0 : (ulong)(unixSec * 10_000_000L + 116444736000000000L);

    private FileInfo ToFileInfo(DavNode n)
    {
        var fi = new FileInfo
        {
            FileAttributes = (uint)(n.IsDir ? FileAttributes.Directory : FileAttributes.Normal),
            FileSize = n.IsDir ? 0 : (ulong)n.Size,
            LastWriteTime = UnixToWin(n.Mtime),
            LastAccessTime = UnixToWin(n.Mtime),
            CreationTime = UnixToWin(n.Ctime > 0 ? n.Ctime : n.Mtime),
            ChangeTime = UnixToWin(n.Mtime),
            IndexNumber = n.FileId > 0 ? (ulong)n.FileId : (ulong)(0x100000000L + n.FileId),
        };
        if (n.IsDir) fi.AllocationSize = 0;
        return fi;
    }

    private FileInfo NodeInfo(WpsNode node)
    {
        long tmpLen;
        lock (node.WriteSync) tmpLen = node.TmpWrite?.Length ?? 0;
        return new FileInfo
        {
            FileAttributes = (uint)(node.IsDir ? FileAttributes.Directory : FileAttributes.Normal),
            FileSize = node.IsDir ? 0 : (ulong)Math.Max(node.Size, tmpLen),
            LastWriteTime = UnixToWin(node.Mtime),
            LastAccessTime = UnixToWin(node.Mtime),
            CreationTime = UnixToWin(node.Ctime > 0 ? node.Ctime : node.Mtime),
            ChangeTime = UnixToWin(node.Mtime),
            IndexNumber = (ulong)Interlocked.Increment(ref _idSeq),
        };
    }

    private async Task<DavNode?> ResolveAsync(string path)
    {
        var p = Norm(path);
        if (p == "/") return await _tree.ResolveAsync("/");
        return await _tree.ResolveAsync(p);
    }

    private WpsNode NewNode(DavNode d, string fullPath)
    {
        return new WpsNode
        {
            Path = fullPath,
            IsDir = d.IsDir,
            IsVirtualRoot = d.IsVirtualRoot,
            GroupId = d.GroupId,
            FileId = d.FileId,
            ParentId = d.ParentId,
            Size = d.Size,
            Mtime = d.Mtime,
            Ctime = d.Ctime,
        };
    }

    // ---------------- lifecycle ----------------

    public override Int32 Init(Object Host0)
    {
        var host = (FileSystemHost)Host0;
        host.SectorSize = 512;
        host.SectorsPerAllocationUnit = 128;
        host.MaxComponentLength = 255;
        host.FileInfoTimeout = 1000;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = false;
        host.PostCleanupWhenModifiedOnly = true;
        host.FlushAndPurgeOnCleanup = true;
        host.VolumeCreationTime = (UInt64)DateTime.UtcNow.ToFileTimeUtc();
        host.VolumeSerialNumber = 0x574D4E53; // WMNS
        return STATUS_SUCCESS;
    }

    public override Int32 GetVolumeInfo(out VolumeInfo VolumeInfo)
    {
        VolumeInfo = default;
        // 真实配额（service-space 接口，10 分钟缓存）；未就绪时以 1PB 兜底
        var (total, used) = _client.GetQuotaSnapshot();
        if (total <= 0)
        {
            VolumeInfo.TotalSize = 1UL << 50;  // 1 PB 兜底
            VolumeInfo.FreeSize = 1UL << 50;
        }
        else
        {
            VolumeInfo.TotalSize = (ulong)Math.Max(0, total);
            VolumeInfo.FreeSize = (ulong)Math.Max(0, total - Math.Max(0, used));
        }
        VolumeInfo.SetVolumeLabel(_label); // 挂载清单里的"名称"：资源管理器里显示为 卷标 (X:)
        return STATUS_SUCCESS;
    }

    public override Int32 GetSecurityByName(String FileName, out UInt32 PFileAttributes, ref Byte[] SecurityDescriptor)
    {
        PFileAttributes = (uint)FileAttributes.Normal;
        SecurityDescriptor = _sd;
        try
        {
            var p = Norm(FileName);
            // 回收站内容：按本地暂存判断存在性
            if (IsRecyclePath(p))
            {
                var lp = RecycleLocalPath(p);
                if (Directory.Exists(lp)) { PFileAttributes = (uint)FileAttributes.Directory; return STATUS_SUCCESS; }
                if (File.Exists(lp)) return STATUS_SUCCESS;
                return STATUS_OBJECT_NAME_NOT_FOUND;
            }
            if (p == "/") { PFileAttributes |= (uint)FileAttributes.Directory; return STATUS_SUCCESS; }
            var node = ResolveAsync(p).GetAwaiter().GetResult();
            if (node == null)
            {
                // 云端没有，但可能是正在写入的文件（下载器写中途再开句柄校验/杀软扫描）：
                // 本地磁盘语义下该文件对系统可见。
                if (_openByPath.TryGetValue(p, out var openN) && !openN.IsDir && openN.Dirty) return STATUS_SUCCESS;
                return STATUS_OBJECT_NAME_NOT_FOUND;
            }
            PFileAttributes = (uint)(node.IsDir ? FileAttributes.Directory : FileAttributes.Normal);
            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            // 网络异常绝不能裸抛出回调（WinFsp 会以内部错误结束，且无日志可查）：
            // QQ/奶牛快传整批下载失败、日志零痕迹就是这种形态。打日志后返回可重试的错误码。
            _log("⚠ 名字解析异常 " + Norm(FileName) + "：" + ex.Message);
            return STATUS_DATA_ERROR;
        }
    }

    public override Int32 GetSecurity(Object FileNode, Object Context, ref Byte[] SecurityDescriptor)
    {
        SecurityDescriptor = _sd;
        return STATUS_SUCCESS;
    }

    public override Int32 SetSecurity(Object FileNode, Object Context,
        AccessControlSections Sections, Byte[] SecurityDescriptor) => STATUS_SUCCESS;

    // ---------------- open/create ----------------

    public override Int32 Open(String FileName, UInt32 CreateOptions, UInt32 GrantedAccess,
        out Object FileNode, out Object Context, out FileInfo FileInfo, out String NormalizedName)
    {
        FileNode = Context = null!; FileInfo = default; NormalizedName = FileName;
        try
        {
            return OpenCore(FileName, CreateOptions, GrantedAccess,
                out FileNode, out Context, out FileInfo, out NormalizedName);
        }
        catch (Exception ex)
        {
            // 回调内网络异常裸抛会变成 WinFsp 内部错误且无日志——统一兜底（可重试错误码 + 日志）
            _log("⚠ 打开异常 " + Norm(FileName) + "：" + ex.Message);
            return STATUS_DATA_ERROR;
        }
    }

    private Int32 OpenCore(String FileName, UInt32 CreateOptions, UInt32 GrantedAccess,
        out Object FileNode, out Object Context, out FileInfo FileInfo, out String NormalizedName)
    {
        FileNode = Context = null!; FileInfo = default; NormalizedName = FileName;
        var p = Norm(FileName);
        if (p == "/")
        {
            // 根目录必须走真实解析：单根模式取 _rootGid（GroupId=0 会导致列目录 403 groupNotExist）
            var root = ResolveAsync("/").GetAwaiter().GetResult();
            var n = root != null ? NewNode(root, "/") : new WpsNode { Path = "/", IsDir = true, IsVirtualRoot = true };
            n.Path = "/";
            FileNode = n; Context = null;
            FileInfo = new FileInfo { FileAttributes = (uint)FileAttributes.Directory, IndexNumber = 0 };
            return STATUS_SUCCESS;
        }
        // 回收站内容：本地暂存目录
        if (IsRecyclePath(p))
        {
            var lp = RecycleLocalPath(p);
            if (!Directory.Exists(lp) && !File.Exists(lp)) return STATUS_OBJECT_NAME_NOT_FOUND;
            var rn = NewRecycledNode(p);
            rn.TmpPath = lp; // 复用本地暂存读取逻辑（Read 的 tmp 分支）
            FileNode = rn; Context = null;
            FileInfo = RecycledFi(rn);
            return STATUS_SUCCESS;
        }
        var d = ResolveAsync(p).GetAwaiter().GetResult();
        if (d == null)
        {
            // 云端没有此文件。但若同路径存在存活节点（正在写入），直接复用——
            // 之前这里返回 NOT_FOUND，下载器/杀软/预览在写中途开第二个句柄就"文件不存在"失败。
            if (_openByPath.TryGetValue(p, out var openN) && !openN.IsDir)
            {
                Interlocked.Increment(ref openN.OpenCount);
                FileNode = openN;
                FileInfo = NodeInfo(openN);
                return STATUS_SUCCESS;
            }
            // "文件不存在"是文件系统的正常应答：Explorer 常以 Open 探测存在性，
            // 旧窗口的过期条目也会触发——不记录，避免正常噪音刷屏误导排查。
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }
        // 云端有此文件，但本地已有存活节点（正在写/刚写完未提交）：本地数据优先
        if (!d.IsDir && _openByPath.TryGetValue(p, out var liveN))
        {
            Interlocked.Increment(ref liveN.OpenCount);
            FileNode = liveN;
            FileInfo = NodeInfo(liveN);
            return STATUS_SUCCESS;
        }
        var node = NewNode(d, p);
        if (d.IsDir)
        {
            FileNode = node;
            FileInfo = NodeInfo(node);
            return STATUS_SUCCESS;
        }
        // 上传中的文件直接读本地暂存；写意图接管前先等该上传完成
        // （防 worker 读完删 tmp 与写入竞争；读句柄不等待，读与 worker 的 FileShare.Read 兼容）
        var wantsWrite = (GrantedAccess & 0x00000002) != 0 || (GrantedAccess & 0x40000000) != 0; // FILE_WRITE_DATA / GENERIC_WRITE
        var pendTmp = _tree.GetPendingTmp(d.GroupId, d.ParentId, d.Name);
        if (pendTmp != null && wantsWrite)
        {
            try { _queue.WaitPendingAsync(d.GroupId, d.ParentId, d.Name).GetAwaiter().GetResult(); } catch { }
            pendTmp = _tree.GetPendingTmp(d.GroupId, d.ParentId, d.Name);
        }
        node.TmpPath = pendTmp ?? "";
        // 注册共享节点：同路径后续句柄复用同一数据流（竞态时复用先到者，丢弃 fresh 壳）
        var kept = RegisterOrReuse(p, node);
        FileNode = kept;
        FileInfo = NodeInfo(kept);
        return STATUS_SUCCESS;
    }

    public override Int32 Create(String FileName, UInt32 CreateOptions, UInt32 GrantedAccess,
        UInt32 FileAttributes, Byte[] SecurityDescriptor, UInt64 AllocationSize,
        out Object FileNode, out Object Context, out FileInfo FileInfo, out String NormalizedName)
    {
        FileNode = Context = null!; FileInfo = default; NormalizedName = FileName;
        try
        {
            return CreateCore(FileName, CreateOptions, GrantedAccess, FileAttributes, SecurityDescriptor, AllocationSize,
                out FileNode, out Context, out FileInfo, out NormalizedName);
        }
        catch (Exception ex)
        {
            // 创建失败必须让下载器看到明确错误码而不是 WinFsp 内部错误，并留下日志线索
            _log("⚠ 创建异常 " + Norm(FileName) + "：" + ex.Message);
            return STATUS_DATA_ERROR;
        }
    }

    private Int32 CreateCore(String FileName, UInt32 CreateOptions, UInt32 GrantedAccess,
        UInt32 FileAttributes, Byte[] SecurityDescriptor, UInt64 AllocationSize,
        out Object FileNode, out Object Context, out FileInfo FileInfo, out String NormalizedName)
    {
        FileNode = Context = null!; FileInfo = default; NormalizedName = FileName;
        var p = Norm(FileName);
        var disposition = CreateOptions >> 24; // 高 8 位：1=OPEN 2=CREATE 3=OPEN_IF 4=OVERWRITE 5=OVERWRITE_IF
        var isDir = (CreateOptions & 1) != 0;  // FILE_DIRECTORY_FILE

        if (p == "/") return STATUS_ACCESS_DENIED;
        // 回收站内容：本地暂存目录中创建（Explorer 删除 = 移入回收站）
        if (IsRecyclePath(p))
        {
            var lp = RecycleLocalPath(p);
            if (isDir)
            {
                Directory.CreateDirectory(lp);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                if (File.Exists(lp) && disposition == 2) return STATUS_OBJECT_NAME_COLLISION;
                using (File.Create(lp)) { }
            }
            var rn = new WpsNode { Path = p, IsDir = isDir, IsRecycled = true, LocalPath = lp, Name = NameOf(p) };
            FileNode = rn; Context = null;
            FileInfo = RecycledFi(rn);
            return STATUS_SUCCESS;
        }
        if (isDir)
        {
            var parent = _tree.ResolveAsync(ParentOf(p)).GetAwaiter().GetResult();
            if (parent == null || !parent.IsDir) return STATUS_OBJECT_NAME_NOT_FOUND;
            var name = NameOf(p);
            var existing = _tree.ResolveAsync(p).GetAwaiter().GetResult();
            if (existing != null)
            {
                if (disposition == 2 /*CREATE*/) return STATUS_OBJECT_NAME_COLLISION;
                FileNode = NewNode(existing, p);
                FileInfo = NodeInfo((WpsNode)FileNode);
                return STATUS_SUCCESS;
            }
            try
            {
                var id = _client.MkdirAsync(parent.GroupId, parent.FileId, name).GetAwaiter().GetResult();
                _tree.Invalidate(parent.GroupId, parent.FileId);
                var node = new WpsNode
                {
                    Path = p, IsDir = true, GroupId = parent.GroupId,
                    FileId = id, ParentId = parent.FileId, Name = name,
                };
                FileNode = node;
                FileInfo = NodeInfo(node);
                return STATUS_SUCCESS;
            }
            catch (WpsException wex) when (wex.Status == 403)
            {
                // WPS 云端权限拒绝。注意：普通成员也可能有上传权限（取决于该群的成员上传设置），
                // 同样的群创建者/管理员不受限——所以 403 时把云端原始错误打出来定位真实原因。
                _log($"⚠ 新建文件夹失败：云端拒绝（HTTP 403）——{p}");
                _log($"   云端详情：{wex.Message}");
                _log("   常见原因：该群未开放成员上传权限（群设置→成员权限）、账号未加入该群、或企业外部访客受限。");
                return STATUS_ACCESS_DENIED;
            }
            catch (Exception ex) { _log("⚠ 新建文件夹失败：" + ex.Message); return STATUS_ACCESS_DENIED; }
        }

        var parentNode = _tree.ResolveAsync(ParentOf(p)).GetAwaiter().GetResult();
        if (parentNode == null || !parentNode.IsDir) return STATUS_OBJECT_NAME_NOT_FOUND;
        if (parentNode.IsVirtualRoot) return STATUS_ACCESS_DENIED;
        var name2 = NameOf(p);
        var exist = _tree.ResolveAsync(p).GetAwaiter().GetResult();
        if (exist != null && !exist.IsDir && disposition == 2 /*CREATE*/) return STATUS_OBJECT_NAME_COLLISION;

        // 同路径已有存活节点（下载器分段并行下载 = 多句柄写同一文件）：复用同一数据流
        if (_openByPath.TryGetValue(p, out var live))
        {
            if (disposition == 2 /*CREATE*/) return STATUS_OBJECT_NAME_COLLISION;
            if (disposition >= 4 /*OVERWRITE / OVERWRITE_IF / SUPERSEDE*/)
            {
                // 覆盖语义：截断本地数据流；云端有旧文件则上传时覆盖
                if (exist != null && !exist.IsDir && exist.FileId > 0) live.OverwriteFileId = exist.FileId;
                lock (live.WriteSync)
                {
                    if (live.TmpWrite != null) live.TmpWrite.SetLength(0);
                    else
                    {
                        if (live.TmpPath.Length == 0) live.TmpPath = NewTmpPath();
                        live.TmpWrite = new FileStream(live.TmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
                    }
                    live.Size = 0;
                    live.Dirty = true;
                }
            }
            Interlocked.Increment(ref live.OpenCount);
            FileNode = live;
            FileInfo = NodeInfo(live);
            return STATUS_SUCCESS;
        }

        var node2 = new WpsNode
        {
            Path = p,
            GroupId = parentNode.GroupId,
            ParentId = parentNode.FileId,
            Name = name2,
            Mtime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        if (exist != null && !exist.IsDir && exist.FileId > 0)
        {
            // 覆盖云端已有文件；pending 条目是负 id，不能当覆盖目标
            node2.OverwriteFileId = exist.FileId;
            node2.Size = 0;
        }
        // 先注册共享节点再开 tmp 流（注册竞态失败时 fresh 壳可安全丢弃）
        var kept = RegisterOrReuse(p, node2);
        if (kept != node2)
        {
            FileNode = kept;
            FileInfo = NodeInfo(kept);
            return STATUS_SUCCESS;
        }
        // 打开本地暂存文件供 Write
        kept.TmpPath = NewTmpPath();
        kept.TmpWrite = new FileStream(kept.TmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
        kept.Dirty = true;
        FileNode = kept;
        FileInfo = NodeInfo(kept);
        return STATUS_SUCCESS;
    }

    public override Int32 Overwrite(Object FileNode, Object Context, UInt32 FileAttributes,
        Boolean ReplaceFileAttributes, UInt64 AllocationSize, out FileInfo FileInfo)
    {
        FileInfo = default;
        var node = (WpsNode)FileNode;
        if (node.IsDir) return STATUS_ACCESS_DENIED;
        try
        {
            lock (node.WriteSync)
            {
                // 已在 Create 里建好暂存文件（disposition OVERWRITE_IF）；FILE_OVERWRITE 回调也走这里
                if (node.TmpWrite == null)
                {
                    node.TmpPath = NewTmpPath();
                    node.TmpWrite = new FileStream(node.TmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
                }
                node.TmpWrite.SetLength(0);
                node.Dirty = true;
                node.Size = 0;
                // FILE_OVERWRITE 打开的是云端已有文件：上传时必须覆盖它而不是新建（否则云端出现重名副本）
                if (node.FileId > 0 && node.OverwriteFileId is null or 0) node.OverwriteFileId = node.FileId;
            }
            FileInfo = NodeInfo(node);
            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            _log("⚠ 覆盖打开异常 " + node.Path + "：" + ex.Message);
            return STATUS_DATA_ERROR;
        }
    }

    // ---------------- io ----------------

    public override Int32 Read(Object FileNode, Object Context, IntPtr Buffer, UInt64 Offset,
        UInt32 Length, out UInt32 PBytesTransferred)
    {
        PBytesTransferred = 0;
        var node = (WpsNode)FileNode;
        if (node.IsDir) return STATUS_NOT_A_DIRECTORY;

        try
        {
            // 1) 本地暂存（上传中/刚写完）优先——与 Write 互斥（共享节点可能正被另一句柄写）
            if (node.Dirty && node.TmpWrite != null)
            {
                lock (node.WriteSync)
                {
                    if (node.TmpWrite == null) return STATUS_END_OF_FILE;
                    var len = node.TmpWrite.Length;
                    if (Offset >= (ulong)len) { PBytesTransferred = 0; return STATUS_END_OF_FILE; }
                    var buf = new byte[Length];
                    node.TmpWrite.Position = (long)Offset;
                    var n = node.TmpWrite.Read(buf, 0, (int)Math.Min(Length, len - (long)Offset));
                    Marshal.Copy(buf, 0, Buffer, n);
                    PBytesTransferred = (uint)n;
                    return STATUS_SUCCESS;
                }
            }
            if (!node.Dirty && node.TmpPath.Length > 0 && File.Exists(node.TmpPath))
            {
                using var fs = File.OpenRead(node.TmpPath);
                var len = fs.Length;
                if (Offset >= (ulong)len) { PBytesTransferred = 0; return STATUS_END_OF_FILE; }
                var buf = new byte[Length];
                fs.Position = (long)Offset;
                var n = fs.Read(buf, 0, (int)Math.Min(Length, len - (long)Offset));
                Marshal.Copy(buf, 0, Buffer, n);
                PBytesTransferred = (uint)n;
                return STATUS_SUCCESS;
            }

            // 2) 云端下载：预读缓冲（一次 Range 请求拉一大块，顺序读/小范围拖动直接命中内存）
            //    同一文件不可并发读——整段加 per-node 锁
            if (node.FileId <= 0) return STATUS_OBJECT_NAME_NOT_FOUND;
            lock (node.ReadSync)
            {
                var size = node.Size;
                if (Offset >= (ulong)size) { PBytesTransferred = 0; return STATUS_END_OF_FILE; }

                // 缓冲未命中：同步下载（单流；预取会与同步流并发打 CDN，实测触发限流停滞，
                // 叠加锁内等待耗尽 WinFsp 线程池导致 Explorer 卡死——已回滚，稳定优先）
                if (node.Buf == null || node.BufFileId != node.FileId ||
                    Offset < (ulong)node.BufStart || Offset >= (ulong)(node.BufStart + node.BufLen))
                {
                    // 预读自适应：Explorer 打开盘符会自动读视频头/尾几十 KB 提取缩略图与时长——
                    // 小请求只拉小预读（512KB），播放器/复制的大请求才拉 16MB；
                    // 顺序前进（接上次缓冲末尾）时预读升级，兼顾流式播放的吞吐。
                        var seq = node.Buf != null && node.BufFileId == node.FileId &&
                                  Offset == (ulong)(node.BufStart + node.BufLen);
                        var want = Length <= 256 * 1024 ? 512L * 1024 : 16L << 20;
                        if (seq) want = Math.Min(want * 4, 16L << 20);
                        var take = (int)Math.Min(size - (long)Offset, want);
                        var buf = new byte[take];
                        // 下载状态可见化：≥1MB 的文件才记录，且 512KB 小预读（Explorer 缩略图探测）不打——
                        // 浏览大文件夹时每秒几十个缩略图请求会刷爆日志（UI 已批处理，但仍降噪）
                        if (node.Size >= 1024 * 1024 && want > (512L << 10))
                            _log($"📥 下载：{node.Path}（{FmtSize(node.Size)}，从 {FmtSize((long)Offset)} 起 {FmtSize(take)}）");
                        var filled = DownloadChunk(node, (long)Offset, buf);
                        if (filled == 0)
                            return STATUS_END_OF_FILE;
                    node.Buf = buf;
                    node.BufStart = (long)Offset;
                    node.BufLen = filled;
                    node.BufFileId = node.FileId;
                }

                // 命中缓冲：直接从内存拷贝
                var skip = (int)(Offset - (ulong)node.BufStart);
                var cnt = (int)Math.Min(Length, (uint)(node.BufLen - skip));
                if (cnt <= 0) { PBytesTransferred = 0; return STATUS_END_OF_FILE; }
                Marshal.Copy(node.Buf!, skip, Buffer, cnt);
                PBytesTransferred = (uint)cnt;
                return STATUS_SUCCESS;
            }
        }
        catch (DownloadStallException ex)
        {
            _log("⚠ 读取停滞 " + node.Path + "：" + ex.Message);
            return STATUS_IO_TIMEOUT;
        }
        catch (Exception ex)
        {
            _log("⚠ 读取失败 " + node.Path + "：" + ex.Message);
            return STATUS_ACCESS_DENIED;
        }
    }

    /// <summary>全局下载闸门：Explorer 缩略图风暴会同时读几十个文件，几十个并发连接触发
    /// CDN 对单 IP 的并发限流（连接挂起不给数据 → 批量 30 秒超时，日志“读取停滞”风暴）。
    /// 信号量把同时活跃的下载连接压到 6 个，风暴排队化；多盘多实例共享同一闸门。</summary>
    private static readonly SemaphoreSlim DownloadGate = new SemaphoreSlim(6, 6);

    /// <summary>下载一块到 buf：六条独立直链分片并行（CDN 按直链限速，多链叠加；分片数与全局闸门对齐）。
    /// 拿不到多链时退回单流。全部无数据时抛 DownloadStallException；返回最长连续前缀。</summary>
    private int DownloadChunk(WpsNode node, long start, byte[] buf)
    {
        var take = buf.Length;
        List<string> urls;
        try { urls = _client.GetDownloadUrlsAsync(node.GroupId, node.FileId, 6).GetAwaiter().GetResult(); }
        catch { urls = new List<string>(); }
        if (urls.Count < 2)
            return DownloadChunkSingle(node, start, buf).GetAwaiter().GetResult();

        var parts = urls.Count;
        var partLen = (take + parts - 1) / parts;
        var done = new int[parts];
        Parallel.For(0, parts, i =>
        {
            var len = Math.Min(partLen, take - i * partLen);
            if (len <= 0) return;
            try { done[i] = DownloadPart(node, start + (long)i * partLen, buf, i * partLen, len, urls[i]).GetAwaiter().GetResult(); }
            catch { }
        });
        // 有效长度 = 最长连续前缀（片 i 不满时其后片即使有数据也有洞，不能计入）
        var filled = 0;
        for (var i = 0; i < parts; i++)
        {
            var len = Math.Min(partLen, take - i * partLen);
            filled += done[i];
            if (done[i] < len) break;
        }
        if (filled == 0)
            throw new DownloadStallException(
                $"下载流 {_cfg.DownloadStallSec} 秒无数据（连接已中断，请重试）");
        return filled;
    }

    /// <summary>单流下载一块（多链不可用时的回退路径）。同样受全局下载闸门约束。</summary>
    private async Task<int> DownloadChunkSingle(WpsNode node, long start, byte[] buf)
    {
        var take = buf.Length;
        var filled = 0;
        var stalled = false;
        var stall = TimeSpan.FromSeconds(_cfg.DownloadStallSec <= 0 ? 15 : _cfg.DownloadStallSec);
        if (!await DownloadGate.WaitAsync(stall))
            throw new DownloadStallException("下载排队超时（并发限流保护）");
        try
        {
            using (var src = await OpenDownloadThrottled(node, start))
            {
                while (filled < take)
                {
                    var t = Task<int>.Factory.StartNew(
                        () => src.Read(buf, filled, take - filled),
                        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    if (!t.Wait(stall)) { stalled = true; break; }
                    var n = t.Result;
                    if (n <= 0) break;
                    filled += n;
                }
            }
        }
        finally { DownloadGate.Release(); }
        if (filled == 0 && stalled)
            throw new DownloadStallException(
                $"下载流 {_cfg.DownloadStallSec} 秒无数据（连接已中断，请重试）");
        return filled;
    }

    /// <summary>用指定直链下载一个分片到 buf[bufOff..]（带不活动超时，停滞保留部分数据）。
    /// 受全局下载闸门约束：排队 15 秒拿不到名额按停滞处理。</summary>
    private async Task<int> DownloadPart(WpsNode node, long start, byte[] buf, int bufOff, int len, string url)
    {
        var filled = 0;
        var stalled = false;
        var stall = TimeSpan.FromSeconds(_cfg.DownloadStallSec <= 0 ? 15 : _cfg.DownloadStallSec);
        if (!await DownloadGate.WaitAsync(stall))
            throw new DownloadStallException("下载排队超时（并发限流保护）");
        try
        {
            using (var src = await _client.OpenDownloadAsync(node.GroupId, node.FileId, start, url))
            {
                while (filled < len)
                {
                    var t = Task<int>.Factory.StartNew(
                        () => src.Read(buf, bufOff + filled, len - filled),
                        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    if (!t.Wait(stall)) { stalled = true; break; }
                    var n = t.Result;
                    if (n <= 0) break;
                    filled += n;
                }
            }
        }
        finally { DownloadGate.Release(); }
        return filled;
    }

    private async Task<Stream> OpenDownloadThrottled(WpsNode node, long offset)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var src = await _client.OpenDownloadAsync(node.GroupId, node.FileId, offset);
                return _down.Limit > 0 ? new ThrottledReadStream(src, _down) : src;
            }
            catch (Exception ex) when (attempt < 2)
            {
                _log("⚠ 下载连接失败，重试(" + (attempt + 1) + "/2)：" + ex.Message);
                await Task.Delay(500 * (attempt + 1));
            }
        }
    }

    public override Int32 Write(Object FileNode, Object Context, IntPtr Buffer, UInt64 Offset,
        UInt32 Length, Boolean WriteToEndOfFile, Boolean ConstrainedIo,
        out UInt32 PBytesTransferred, out FileInfo FileInfo)
    {
        PBytesTransferred = 0;
        FileInfo = default;
        var node = (WpsNode)FileNode;
        if (node.IsDir) return STATUS_ACCESS_DENIED;
        var buf = new byte[Length];
        Marshal.Copy(Buffer, buf, 0, (int)Length);
        try
        {
            lock (node.WriteSync)
            {
                if (node.IsRecycled)
                {
                    // 回收站内文件：写本地暂存文件
                    if (node.TmpWrite == null)
                        node.TmpWrite = new FileStream(node.LocalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
                }
                else if (node.TmpWrite == null)
                {
                    // 已有暂存内容（pending 上传残留/写中途再开句柄）：沿用不截断——
                    // 之前 FileMode.Create 会把已有数据清零，分段下载器第二段写就把第一段毁了
                    if (node.TmpPath.Length > 0 && File.Exists(node.TmpPath))
                        node.TmpWrite = new FileStream(node.TmpPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
                    else if (node.FileId > 0)
                    {
                        // 原地修改云端已有文件：先物化云端内容（本地磁盘语义：改的是原文件）
                        node.TmpPath = NewTmpPath();
                        MaterializeToTmp(node);
                        node.TmpWrite = new FileStream(node.TmpPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
                    }
                    else
                    {
                        node.TmpPath = NewTmpPath();
                        node.TmpWrite = new FileStream(node.TmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
                    }
                    node.Dirty = true;
                }
                if (WriteToEndOfFile) node.TmpWrite.Seek(0, SeekOrigin.End);
                else node.TmpWrite.Seek((long)Offset, SeekOrigin.Begin);
                node.TmpWrite.Write(buf, 0, (int)Length);
                node.TmpWrite.Flush();
                if (!node.IsRecycled) node.Dirty = true;
                PBytesTransferred = Length;
            }
            FileInfo = NodeInfo(node);
            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            _log("⚠ 写入失败 " + node.Path + "：" + ex.Message);
            return STATUS_ACCESS_DENIED;
        }
    }

    public override Int32 Flush(Object FileNode, Object Context, out FileInfo FileInfo)
    {
        FileInfo = default;
        var node = (WpsNode)FileNode;
        lock (node.WriteSync) node.TmpWrite?.Flush();
        FileInfo = NodeInfo(node);
        return STATUS_SUCCESS;
    }

    public override Int32 GetFileInfo(Object FileNode, Object Context, out FileInfo FileInfo)
    {
        FileInfo = default;
        var node = (WpsNode)FileNode;
        try
        {
            if (node.IsRecycled) { FileInfo = RecycledFi(node); return STATUS_SUCCESS; }
            if (!node.IsDir && node.FileId > 0 && !node.Dirty)
            {
                // 尽量拿云端最新大小
                var d = _tree.ResolveAsync(node.Path).GetAwaiter().GetResult();
                if (d != null && !d.IsDir) node.Size = d.Size;
            }
            FileInfo = NodeInfo(node);
            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            // 元数据查询失败不致命：用本地已知信息应答，不让 Explorer/下载器崩溃
            _log("⚠ 查询文件信息异常 " + node.Path + "：" + ex.Message);
            FileInfo = NodeInfo(node);
            return STATUS_SUCCESS;
        }
    }

    public override Int32 SetBasicInfo(Object FileNode, Object Context, UInt32 FileAttributes,
        UInt64 CreationTime, UInt64 LastAccessTime, UInt64 LastWriteTime, UInt64 ChangeTime,
        out FileInfo FileInfo)
    {
        // 云端不提供设置时间接口；返回当前元数据
        FileInfo = default;
        var node = (WpsNode)FileNode;
        FileInfo = NodeInfo(node);
        return STATUS_SUCCESS;
    }

    public override Int32 SetFileSize(Object FileNode, Object Context, UInt64 NewSize,
        Boolean SetAllocationSize, out FileInfo FileInfo)
    {
        FileInfo = default;
        var node = (WpsNode)FileNode;
        try
        {
            lock (node.WriteSync)
            {
                if (SetAllocationSize)
                {
                    // 预分配（SetAllocationInfo）：不改 EOF/内容——本地盘语义。
                    // 若同步扩展 tmp 长度，取消的下载会留下"全零尾巴"被当真实内容上传，文件损坏。
                }
                else if (node.TmpWrite != null)
                {
                    // SetEndOfFile：已有本地数据流，直接调整（扩展部分读出为零，同本地盘）
                    node.TmpWrite.SetLength((long)NewSize);
                    node.Dirty = true;
                    node.Size = (long)NewSize;
                }
                else if (node.TmpPath.Length > 0 && File.Exists(node.TmpPath))
                {
                    // 接管已有暂存（pending 残留）：调整其长度
                    using var fs = new FileStream(node.TmpPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    fs.SetLength((long)NewSize);
                    node.Dirty = true;
                    node.Size = (long)NewSize;
                }
                else if (node.FileId > 0)
                {
                    // 改云端已有文件的 EOF：先物化内容再截断/扩展（罕见路径）
                    node.TmpPath = NewTmpPath();
                    MaterializeToTmp(node);
                    using var fs = new FileStream(node.TmpPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    fs.SetLength((long)NewSize);
                    node.Dirty = true;
                    node.Size = (long)NewSize;
                }
                else
                {
                    // 尚无数据的本地新文件：置 EOF（内容全零）
                    if (node.TmpPath.Length == 0) node.TmpPath = NewTmpPath();
                    using var fs = new FileStream(node.TmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
                    fs.SetLength((long)NewSize);
                    node.Dirty = true;
                    node.Size = (long)NewSize;
                }
            }
            FileInfo = NodeInfo(node);
            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            _log("⚠ 设置文件大小失败 " + node.Path + "：" + ex.Message);
            return STATUS_ACCESS_DENIED;
        }
    }

    // ---------------- delete/rename ----------------

    public override Int32 CanDelete(Object FileNode, Object Context, String FileName) => STATUS_SUCCESS;

    public override Int32 SetDelete(Object FileNode, Object Context, String FileName, Boolean DeleteFile)
    {
        var node = (WpsNode)FileNode;
        node.DeleteMarked = DeleteFile;
        if (DeleteFile) _log("🗑 删除请求：" + node.Path + (node.IsDir ? "（文件夹）" : ""));
        return STATUS_SUCCESS;
    }

    public override Int32 Rename(Object FileNode, Object Context, String FileName,
        String NewFileName, Boolean ReplaceIfExists)
    {
        var node = (WpsNode)FileNode;
        var dst = Norm(NewFileName);
        var dstIsRecycle = dst.Contains("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase);
        var srcIsRecycle = IsRecyclePath(node.Path) || node.IsRecycled;

        // 回收站内部移动/重命名：纯本地操作
        if (srcIsRecycle && dstIsRecycle)
        {
            try
            {
                var dstLp = RecycleLocalPath(dst);
                Directory.CreateDirectory(Path.GetDirectoryName(dstLp)!);
                File.Move(node.LocalPath, dstLp, ReplaceIfExists);
                node.Path = dst; node.LocalPath = dstLp; node.Name = NameOf(dst);
                return STATUS_SUCCESS;
            }
            catch (Exception ex) { _log("⚠ 回收站内移动失败：" + ex.Message); return STATUS_ACCESS_DENIED; }
        }
        // 回收站内文件移出（还原）：云端已删除，无法还原
        if (srcIsRecycle && !dstIsRecycle)
        {
            _log("⚠ 回收站内文件不支持还原（云端已删除）：" + node.Path);
            return STATUS_ACCESS_DENIED;
        }

        // 删除 = 移入回收站：云端真删源 + 本地入桶（占位/暂存副本）
        if (dstIsRecycle && !node.IsDir)
        {
            _log("🗑 删除请求（移入回收站）：" + node.Path);
            try
            {
                var srcLp = "";
                if (node.FileId == 0)
                {
                    var fresh = _tree.ResolveAsync(node.Path).GetAwaiter().GetResult();
                    if (fresh != null) { node.GroupId = fresh.GroupId; node.FileId = fresh.FileId; }
                }
                if (node.FileId < 0)
                {
                    var ok = _queue.WaitPendingAsync(node.GroupId, node.ParentId, node.Name).GetAwaiter().GetResult();
                    if (ok)
                    {
                        var fresh = _tree.ResolveAsync(node.Path).GetAwaiter().GetResult();
                        if (fresh != null) { node.GroupId = fresh.GroupId; node.FileId = fresh.FileId; }
                    }
                }
                // 源若在本地暂存过（刚上传），把内容搬进回收站；否则占位
                if (node.TmpPath.Length > 0 && File.Exists(node.TmpPath))
                {
                    var dstLp = RecycleLocalPath(dst);
                    Directory.CreateDirectory(Path.GetDirectoryName(dstLp)!);
                    try { File.Move(node.TmpPath, dstLp, ReplaceIfExists); }
                    catch { using (File.Create(dstLp)) { } }
                    srcLp = dstLp;
                }
                if (srcLp.Length == 0)
                {
                    var dstLp = RecycleLocalPath(dst);
                    Directory.CreateDirectory(Path.GetDirectoryName(dstLp)!);
                    if (!File.Exists(dstLp)) using (File.Create(dstLp)) { }
                }

                if (node.FileId > 0)
                {
                    // 云端删除走后台队列：Rename 立即返回，Explorer 不卡顿（退出前统一等待清空）
                    _queue.EnqueueDelete(node.GroupId, node.FileId, node.ParentId, node.IsDir);
                }
                else
                    _log("⚠ 移入回收站时云端找不到源文件（可能已被删除）：" + node.Path);

                _tree.Invalidate(node.GroupId, node.ParentId);
                // 句柄转为回收站节点
                node.Path = dst; node.IsRecycled = true; node.IsDir = false;
                node.LocalPath = RecycleLocalPath(dst); node.Name = NameOf(dst);
                node.FileId = -1; node.Dirty = false;
                _log("✅ 已移入回收站：" + node.Path);
                return STATUS_SUCCESS;
            }
            catch (Exception ex)
            {
                _log("⚠ 删除失败 " + node.Path + "：" + ex.Message);
                return STATUS_ACCESS_DENIED;
            }
        }

        try
        {
            // 源若还在上传，先等它完成
            if (node.FileId < 0)
            {
                var ok = _queue.WaitPendingAsync(node.GroupId, node.ParentId, node.Name).GetAwaiter().GetResult();
                var fresh = _tree.ResolveAsync(node.Path).GetAwaiter().GetResult();
                if (fresh != null) { node.FileId = fresh.FileId; node.Size = fresh.Size; }
                if (node.FileId <= 0 && !ok) return STATUS_OBJECT_NAME_NOT_FOUND;
            }
            else
            {
                var fresh = _tree.ResolveAsync(node.Path).GetAwaiter().GetResult();
                if (fresh != null) { node.FileId = fresh.FileId; node.ParentId = fresh.ParentId; }
            }

            var dstExists = _tree.ResolveAsync(dst).GetAwaiter().GetResult();
            if (dstExists != null)
            {
                if (!ReplaceIfExists) return STATUS_OBJECT_NAME_COLLISION;
                if (dstExists.IsDir) return STATUS_ACCESS_DENIED;
                _client.DeleteAsync(dstExists.GroupId, dstExists.FileId).GetAwaiter().GetResult();
                _tree.Invalidate(dstExists.GroupId, dstExists.ParentId);
            }

            var (gid, pid, name) = _tree.ResolveDestAsync(dst).GetAwaiter().GetResult();
            var srcPath = node.Path;
            if (gid == node.GroupId && pid == node.ParentId)
            {
                if (name != node.Name)
                    _client.RenameAsync(node.GroupId, node.FileId, name).GetAwaiter().GetResult();
            }
            else
            {
                _client.MoveAsync(node.GroupId, node.FileId, gid, pid).GetAwaiter().GetResult();
                if (name != node.Name)
                    _client.RenameAsync(gid, node.FileId, name).GetAwaiter().GetResult();
            }

            var srcParent = _tree.ResolveAsync(ParentOf(srcPath)).GetAwaiter().GetResult();
            if (srcParent != null) _tree.Invalidate(srcParent.GroupId, srcParent.FileId);
            _tree.Invalidate(gid, pid);

            node.Path = dst;
            node.GroupId = gid;
            node.ParentId = pid;
            node.Name = name;
            // 同步共享节点表：改名/移动后 key 变化（否则旧 key 泄漏，后续 Open 命中过期节点）
            if (_openByPath.TryGetValue(srcPath, out var regN) && ReferenceEquals(regN, node))
            {
                _openByPath.TryRemove(srcPath, out _);
                _openByPath[dst] = node;
            }
            // 关键：重新解析拿新 FileId（否则之后删除/读写会用 0 号 id 而失败）
            var freshDst = _tree.ResolveAsync(dst).GetAwaiter().GetResult();
            if (freshDst != null)
            {
                node.FileId = freshDst.FileId;
                node.Size = freshDst.Size;
                node.Mtime = freshDst.Mtime;
            }
            return STATUS_SUCCESS;
        }
        catch (Exception ex) { _log("⚠ 重命名/移动失败 " + node.Path + "：" + ex.Message); return STATUS_ACCESS_DENIED; }
    }

    // ---------------- directory ----------------

    private sealed class DirEnum
    {
        public List<(string Name, FileInfo Fi)> Items = new();
        public int Index;
        public long CreatedMs = Environment.TickCount64;
    }

    public override Boolean ReadDirectoryEntry(Object FileNode, Object Context, String Pattern,
        String Marker, ref Object Enumerator, out String FileName, out FileInfo FileInfo)
    {
        FileName = ""; FileInfo = default;
        var node = (WpsNode)FileNode;
        try
        {
            // 惰性枚举：Enumerator 是跨调用的游标（winfsp 基类会反复调用直到我们返回 false）。
            // 注：winfsp 每次枚举（每个 IRP）都会传入新的空 Enumerator，无需手动重建；
            // 列表的"新鲜度"由 DavTree 缓存（cache_ttl）控制。
            if (Enumerator is not DirEnum en)
            {
                en = new DirEnum();
                // 回收站目录：枚举本地暂存内容
                if (node.IsRecycled)
                {
                    en.Items = Directory.Exists(node.LocalPath)
                        ? new DirectoryInfo(node.LocalPath).GetFileSystemInfos()
                            .Select(fsi => (fsi.Name, LocalFi(fsi)))
                            .ToList()
                        : new List<(string Name, FileInfo Fi)>();
                }
                else if (node.IsDir && node.Path == "/" && node.IsVirtualRoot)
                {
                    // 聚合模式的虚拟根：列出所有网盘（个人 + 团队）
                    en.Items = _tree.ListRootAsync().GetAwaiter().GetResult()
                        .Select(e => (e.Name, DirFi(e))).ToList();
                }
                else
                {
                    en.Items = _tree.ListDirAsync(node.GroupId, node.FileId).GetAwaiter().GetResult()
                        .Select(e => e.IsDir ? (e.Name, DirFi(e)) : (e.Name, FileFi(e))).ToList();
                }
                Enumerator = en;
            }

            // Marker 是重启枚举点（仅首次游标为 0 时定位到该名字之后）
            if (Marker != null && en.Index == 0)
            {
                var mi = en.Items.FindIndex(x => string.Equals(x.Name, Marker, StringComparison.OrdinalIgnoreCase));
                en.Index = mi >= 0 ? mi + 1 : 0;
            }

            if (en.Index >= en.Items.Count) return false;
            var cur = en.Items[en.Index];
            en.Index++;
            FileName = cur.Name;
            FileInfo = cur.Fi;
            return true;
        }
        catch (Exception ex)
        {
            _log("⚠ 列目录失败 " + node.Path + "：" + ex.Message);
            return false;
        }
    }

    private FileInfo LocalFi(string path)
    {
        var isDir = Directory.Exists(path);
        var fi = new FileInfo
        {
            FileAttributes = (uint)(isDir ? FileAttributes.Directory : FileAttributes.Normal),
        };
        var sysFi = new System.IO.FileInfo(path);
        if (!isDir && sysFi.Exists) fi.FileSize = (ulong)sysFi.Length;
        var ft = sysFi.Exists ? (ulong)sysFi.LastWriteTimeUtc.ToFileTimeUtc() : (ulong)DateTime.UtcNow.ToFileTimeUtc();
        fi.LastWriteTime = ft;
        fi.LastAccessTime = ft;
        fi.IndexNumber = (ulong)Interlocked.Increment(ref _idSeq);
        return fi;
    }

    private FileInfo LocalFi(FileSystemInfo fsi)
    {
        var isDir = fsi.Attributes.HasFlag(FileAttributes.Directory);
        var fi = new FileInfo
        {
            FileAttributes = (uint)(isDir ? FileAttributes.Directory : FileAttributes.Normal),
        };
        if (!isDir && fsi.Exists) fi.FileSize = (ulong)((System.IO.FileInfo)fsi).Length;
        var ft = (ulong)fsi.LastWriteTimeUtc.ToFileTimeUtc();
        fi.LastWriteTime = ft;
        fi.LastAccessTime = ft;
        fi.IndexNumber = (ulong)Interlocked.Increment(ref _idSeq);
        return fi;
    }

    private FileInfo DirFi(FileInfoDto e) => new()
    {
        FileAttributes = (uint)FileAttributes.Directory,
        LastWriteTime = UnixToWin(e.Mtime),
        LastAccessTime = UnixToWin(e.Mtime),
        CreationTime = UnixToWin(e.Ctime > 0 ? e.Ctime : e.Mtime),
        IndexNumber = (ulong)Interlocked.Increment(ref _idSeq),
    };

    private FileInfo FileFi(FileInfoDto e) => new()
    {
        FileAttributes = (uint)FileAttributes.Normal,
        FileSize = (ulong)e.Size,
        LastWriteTime = UnixToWin(e.Mtime),
        LastAccessTime = UnixToWin(e.Mtime),
        CreationTime = UnixToWin(e.Ctime > 0 ? e.Ctime : e.Mtime),
        IndexNumber = e.Id > 0 ? (ulong)e.Id : (ulong)(0x100000000L + e.Id),
    };

    public override Int32 GetDirInfoByName(Object FileNode, Object Context, String FileName,
        out String NormalizedName, out FileInfo FileInfo)
    {
        NormalizedName = FileName; FileInfo = default;
        var node = (WpsNode)FileNode;
        try
        {
            // 回收站目录：本地子项
            if (node.IsRecycled)
            {
                var lp = Path.Combine(node.LocalPath, FileName);
                if (!Directory.Exists(lp) && !File.Exists(lp)) return STATUS_OBJECT_NAME_NOT_FOUND;
                FileInfo = LocalFi(lp);
                return STATUS_SUCCESS;
            }
            var childPath = node.Path.TrimEnd('/') + "/" + FileName;
            var d = _tree.ResolveAsync(childPath).GetAwaiter().GetResult();
            if (d == null) return STATUS_OBJECT_NAME_NOT_FOUND;
            FileInfo = d.IsDir ? DirFi(new FileInfoDto { Name = d.Name, Mtime = d.Mtime, Ctime = d.Ctime, Id = d.FileId })
                               : FileFi(new FileInfoDto { Name = d.Name, Mtime = d.Mtime, Ctime = d.Ctime, Id = d.FileId, Size = d.Size });
            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            _log("⚠ 子项解析异常 " + node.Path + "/" + FileName + "：" + ex.Message);
            return STATUS_DATA_ERROR;
        }
    }

    public override void Cleanup(Object FileNode, Object Context, String FileName, UInt32 Flags)
    {
        var node = (WpsNode)FileNode;
        // 回收站内容：删除=清本地暂存；修改不上传
        if (node.IsRecycled)
        {
            const UInt32 CleanupDel = 0x1;
            // 只看 WinFsp 的 Delete 标志：Explorer 用 FILE_DELETE_ON_CLOSE 打开时不会调用
            // SetDelete（DeleteMarked 恒为 false），若再检查 DeleteMarked 会导致删除被静默跳过。
            if ((Flags & CleanupDel) != 0)
            {
                try
                {
                    if (node.IsDir) Directory.Delete(node.LocalPath, true);
                    else File.Delete(node.LocalPath);
                    _log("🗑 已从回收站清除：" + node.Path);
                }
                catch (Exception ex) { _log("⚠ 清除回收站文件失败：" + ex.Message); }
            }
            try { node.TmpWrite?.Dispose(); node.TmpWrite = null; } catch { }
            return;
        }
        // 引用计数：还有其他句柄在用（分段下载多句柄/并发写）时不提交上传/删除——
        // 之前每个句柄 Cleanup 都触发一次提交，第一段刚写完就把半截文件传上去了
        if (!node.IsDir && Interlocked.Decrement(ref node.OpenCount) != 0) return;
        _openByPath.TryRemove(node.Path, out _);

        const UInt32 CleanupDelete = 0x1;
        // 只看 WinFsp 的 Delete 标志（权威信号）：Explorer 删除文件时用 FILE_DELETE_ON_CLOSE
        // 打开句柄，WinFsp 不会调用 SetDelete，DeleteMarked 恒为 false——
        // 之前这里要求 DeleteMarked 为真，导致 Explorer 的删除被静默跳过（文件永远删不掉）。
        if ((Flags & CleanupDelete) != 0)
        {
            _log("🗑 正在删除（云端同步）：" + node.Path + (node.IsDir ? "（文件夹）" : ""));
            try
            {
                if (node.FileId == 0)
                {
                    // Rename 后解析延迟等场景：按路径重新拿真实 id
                    var fresh = _tree.ResolveAsync(node.Path).GetAwaiter().GetResult();
                    if (fresh != null) { node.GroupId = fresh.GroupId; node.FileId = fresh.FileId; node.IsDir = fresh.IsDir; }
                }
                if (node.FileId > 0)
                {
                    // 云端删除一律转后台队列：Cleanup 立即返回，Explorer 不卡顿
                    // （与回收站路径同款设计；失败会在后台日志记录，队列自带 300s 超时）。
                    // 墓碑立即生效：后台删除完成前，目录列表不会"复活"该文件。
                    _tree.AddTombstone(node.FileId);
                    _queue.EnqueueDelete(node.GroupId, node.FileId, node.ParentId, node.IsDir);
                    _log("🗑 已转入后台删除：" + node.Path);
                }
                else if (node.FileId < 0)
                {
                    // 上传中的文件：等 worker 结果，成功则云端删，失败则清本地
                    var ok = _queue.WaitPendingAsync(node.GroupId, node.ParentId, node.Name).GetAwaiter().GetResult();
                    if (ok)
                    {
                        var fresh = _tree.ResolveAsync(node.Path).GetAwaiter().GetResult();
                        if (fresh != null && fresh.FileId > 0)
                            _client.DeleteTreeAsync(fresh.GroupId, fresh.FileId, fresh.IsDir).GetAwaiter().GetResult();
                        _log("✅ 已删除（上传中文件）：" + node.Path);
                    }
                    else
                    {
                        var tmp = _tree.GetPendingTmp(node.GroupId, node.ParentId, node.Name);
                        _tree.RemovePending(node.GroupId, node.ParentId, node.Name);
                        if (tmp != null) { try { File.Delete(tmp); } catch { } }
                        _log("✅ 已取消上传并移除：" + node.Path);
                    }
                }
                else
                {
                    // 文件尚未同步到云端（刚复制还在队列/上传失败/列表延迟）：本地直接清除
                    _tree.RemovePending(node.GroupId, node.ParentId, node.Name);
                    if (node.TmpPath.Length > 0) { try { File.Delete(node.TmpPath); } catch { } }
                    _log("✅ 已删除（文件尚未同步到云端）：" + node.Path);
                }
                _tree.Invalidate(node.GroupId, node.ParentId);
                _tree.Invalidate(node.GroupId, node.FileId);
            }
            catch (Exception ex) { _log("⚠ 删除失败 " + node.Path + "：" + ex.Message); }
            return;
        }

        if (node.IsDir) return; // 目录不参与下面的"修改回写"逻辑

        // 最后一个句柄关闭且有修改 → 入后台上传队列（立即返回，不阻塞 Explorer）
        // tmp 就绪判定包含"仅 SetFileSize 物化过"的情况（TmpWrite 为 null 但 tmp 文件已存在）
        var tmpReady = node.TmpWrite != null || (node.TmpPath.Length > 0 && File.Exists(node.TmpPath));
        if (node.Dirty && tmpReady)
        {
            lock (node.WriteSync)
            {
                node.TmpWrite?.Dispose();
                node.TmpWrite = null;
            }
            try
            {
                var hashes = ComputeHashes(node.TmpPath);
                _queue.WaitSlotAsync(hashes.Size).GetAwaiter().GetResult();
                _queue.WaitPendingAsync(node.GroupId, node.ParentId, node.Name).GetAwaiter().GetResult();
                var old = _tree.GetPendingTmp(node.GroupId, node.ParentId, node.Name);
                if (old != null && old != node.TmpPath) { try { File.Delete(old); } catch { } }
                _tree.AddPending(node.GroupId, node.ParentId, node.Name, hashes.Size, node.TmpPath);
                if (!_queue.Enqueue(node.TmpPath, hashes, node.GroupId, node.ParentId, node.Name, node.OverwriteFileId))
                {
                    _tree.RemovePending(node.GroupId, node.ParentId, node.Name);
                    using var fs = File.OpenRead(node.TmpPath);
                    _client.UploadAsync(node.GroupId, node.ParentId, node.Name, fs, hashes, node.OverwriteFileId)
                        .GetAwaiter().GetResult();
                    _tree.Invalidate(node.GroupId, node.ParentId);
                    try { File.Delete(node.TmpPath); } catch { }
                }
            }
            catch (Exception ex)
            {
                _log("⚠ 上传提交失败 " + node.Path + "：" + ex.Message);
                try { File.Delete(node.TmpPath); } catch { }
            }
        }
    }

    public override void Close(Object FileNode, Object Context)
    {
        var node = (WpsNode)FileNode;
        try
        {
            // 共享节点：还有句柄未走完 Cleanup（另一句柄可能还在写 tmp）时不释放
            if (Volatile.Read(ref node.OpenCount) > 0) return;
            // 释放预读缓冲（单文件可达 16MB）：最后一个句柄关闭即归还，
            // 否则看过的每个大视频都常驻内存（DavTree 缓存的 node 会一直引用它）。
            node.Buf = null;
            node.BufLen = 0;
            node.BufNext = null;        // 预取缓冲一并释放（预取线程完成后发现 ready 被清即作废）
            Interlocked.Exchange(ref node.BufNextReady, 0);
            node.TmpWrite?.Dispose();
            // 回收站文件的 LocalPath 是真实内容，不能删
            if (!node.Dirty && !node.IsRecycled && node.TmpPath.Length > 0)
            {
                try { File.Delete(node.TmpPath); } catch { }
            }
        }
        catch { }
    }

    private static Hashes ComputeHashes(string path)
    {
        using var h1 = System.Security.Cryptography.SHA1.Create();
        using var h256 = System.Security.Cryptography.SHA256.Create();
        using var h5 = System.Security.Cryptography.MD5.Create();
        long size = 0;
        var buffer = new byte[1024 * 1024];
        using var fs = File.OpenRead(path);
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            size += read;
            h1.TransformBlock(buffer, 0, read, null, 0);
            h256.TransformBlock(buffer, 0, read, null, 0);
            h5.TransformBlock(buffer, 0, read, null, 0);
        }
        h1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        h256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        h5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return new Hashes
        {
            Sha1 = Convert.ToHexString(h1.Hash!).ToLowerInvariant(),
            Sha256 = Convert.ToHexString(h256.Hash!).ToLowerInvariant(),
            Md5 = Convert.ToHexString(h5.Hash!).ToLowerInvariant(),
            Size = size,
        };
    }

    private static string ParentOf(string path)
    {
        var idx = path.TrimEnd('/').LastIndexOf('/');
        return idx <= 0 ? "/" : path[..idx];
    }

    private static string NameOf(string path)
    {
        var p = path.TrimEnd('/');
        var idx = p.LastIndexOf('/');
        return idx < 0 ? p : p[(idx + 1)..];
    }
}
