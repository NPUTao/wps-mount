using System.Net;
using System.Text;
using System.Threading.Channels;
using System.Xml.Linq;

namespace WpsMount;

public sealed class DavException : Exception
{
    public int Status { get; }
    public DavException(int status, string message) : base(message) => Status = status;
}

public sealed class DavNode
{
    public bool IsDir { get; init; }
    public bool IsVirtualRoot { get; init; }
    public long GroupId { get; init; }
    public long FileId { get; init; }
    public long ParentId { get; init; }
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public long Mtime { get; init; }
    public long Ctime { get; init; }
}

/// <summary>把 WPS 云盘树映射为 WebDAV 节点（含目录缓存与根目录选择）。</summary>
public sealed class DavTree
{
    private static readonly string[] RootHints = ["我的云文档", "个人空间", "我的文档", "个人盘"];

    private readonly IWpsClient _client;
    private readonly double _ttl;
    private readonly string _rootRequest;
    private readonly object _lock = new();

    private List<WpsGroup> _groups = [];
    private double _groupsTs;
    private Dictionary<string, WpsGroup> _dirNames = [];
    private Dictionary<(long, long), (double Ts, List<FileInfoDto> Entries)> _cache = [];

    // 正在后台上传的条目（PUT 已返回 201，数据在 tmp 文件里，Worker 正在推到云端）
    private readonly Dictionary<(long Gid, long Pid, string Name), (FileInfoDto Entry, string TmpPath)> _pending = new();
    private long _pendingIdSeq;

    private bool _single = true;
    private long _rootGid;
    private string _rootName = "";
    /// <summary>聚合模式："all"=全部、"personal"=仅个人空间、"team"=仅团队/知识库（空=单根）</summary>
    private string _aggKind = "";
    /// <summary>单根模式下根目录的父 id：0=网盘根；非 0=把组内某个子目录挂为盘根（如 2026电信大家庭/8班）</summary>
    private long _rootFolderId;
    private readonly List<string> _rootFolderParts = [];
    /// <summary>多根模式（'+' 分隔的多个根挂为一个盘，如 我的云文档+团队文档）：原始 spec 与解析结果</summary>
    private bool _multi;
    private readonly List<string> _multiRoots = [];
    private List<(string Name, long Gid, long FolderId)> _multiResolved = [];

    public DavTree(IWpsClient client, int cacheTtl, string rootGroup)
    {
        _client = client;
        _ttl = Math.Max(0, cacheTtl);
        _rootRequest = (rootGroup ?? "").Trim();
        // 多根模式："我的云文档+团队文档" = 一个盘里并列多个根；
        // 每段可为 组名 / 组名/子目录 / personal / team / *
        if (_rootRequest.Contains('+'))
        {
            _multi = true;
            foreach (var s in _rootRequest.Split('+'))
            {
                var t = s.Trim();
                if (t.Length > 0) _multiRoots.Add(t);
            }
        }
    }

    public async Task<string> GetRootDisplayNameAsync()
    {
        await EnsureGroupsAsync();
        if (_multi) return "WPS 云盘（" + _multiResolved.Count + " 个根）";
        return _single ? _rootName : _aggKind switch
        {
            "personal" => "个人空间",
            "team" => "团队文档",
            _ => "WPS 云盘（全部网盘）",
        };
    }

    /// <summary>
    /// 列出挂载根目录内容：单根模式 = 该网盘根目录；
    /// 聚合模式（root_group="*"|"personal"|"team"）= 对应网盘集合作为一级目录。
    /// </summary>
    public async Task<List<FileInfoDto>> ListRootAsync()
    {
        await EnsureGroupsAsync();
        if (_multi)
            return _multiResolved.Select(r => new FileInfoDto
            {
                GroupId = r.Gid, ParentId = 0,
                Id = r.FolderId != 0 ? r.FolderId : r.Gid,
                Name = r.Name, Ftype = "folder",
            }).ToList();
        if (_single) return await ListDirAsync(_rootGid, _rootFolderId);
        lock (_lock)
        {
            IEnumerable<WpsGroup> groups = _groups;
            if (_aggKind == "personal") groups = groups.Where(g => g.Kind == "personal");
            else if (_aggKind == "team") groups = groups.Where(g => g.Kind != "personal");
            return groups.Select(g => new FileInfoDto
            {
                GroupId = g.GroupId,
                ParentId = 0,
                Id = g.GroupId,
                Name = Sanitize(g.Name), // 与 ResolveAsync 的目录名解析一致
                Ftype = "folder",
            }).ToList();
        }
    }

    private static string Sanitize(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var sb = new StringBuilder();
        foreach (var ch in name) sb.Append("\\/:*?\"<>|".Contains(ch) ? '_' : ch);
        var s = sb.ToString().Trim().TrimEnd('.');
        return s;
    }

    private async Task EnsureGroupsAsync(bool force = false)
    {
        Task flight;
        lock (_lock)
        {
            var now = Environment.TickCount64 / 1000.0;
            if (!force && _groups.Count > 0 && now - _groupsTs <= Math.Max(_ttl * 10, 60)) return;
            // singleflight：并发解析（第三方下载器同时创建几十个文件）合并为一次拉取——
            // ListGroupsAsync 本身是 3-4 个云端调用，37 个并发 Create 不合并就是上百请求风暴，
            // 触发 WPS 限流后 Create 回调抛异常 → 下载器整批失败。
            if (_groupsFlight != null) flight = _groupsFlight;
            else { flight = FetchGroupsAsync(); _groupsFlight = flight; }
        }
        await flight;
    }

    private Task? _groupsFlight;

    private async Task FetchGroupsAsync()
    {
        try
        {
            var groups = await _client.ListGroupsAsync();
            var mapping = new Dictionary<string, WpsGroup>();
            foreach (var g in groups)
            {
                var baseName = Sanitize(g.Name);
                if (string.IsNullOrEmpty(baseName)) baseName = "group-" + g.GroupId;
                var name = baseName;
                if (mapping.ContainsKey(name)) name = baseName + " (" + g.GroupId + ")";
                var i = 2;
                while (mapping.ContainsKey(name)) name = baseName + " (" + g.GroupId + ")-" + i++;
                mapping[name] = g;
            }
            lock (_lock)
            {
                _groups = groups;
                _dirNames = mapping;
                _groupsTs = Environment.TickCount64 / 1000.0;
                SelectRoot();
            }
            await ResolveRootFolderAsync();
        }
        finally
        {
            lock (_lock) _groupsFlight = null;
        }
    }

    /// <summary>单根模式下，若根请求含子目录（如 2026电信大家庭/8班），逐层定位根目录 id；
    /// 多根模式下，把每段 spec 解析为（显示名, 组id, 目录id）。</summary>
    private async Task ResolveRootFolderAsync()
    {
        if (_multi)
        {
            var resolved = new List<(string, long, long)>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var spec in _multiRoots)
            {
                // 特殊段：personal / team / * 展开为对应的组
                var picks = spec switch
                {
                    "personal" => _groups.Where(g => g.Kind == "personal").ToList(),
                    "team" => _groups.Where(g => g.Kind != "personal").ToList(),
                    "*" => _groups.ToList(),
                    _ => new List<WpsGroup>(),
                };
                if (picks.Count > 0)
                {
                    foreach (var g in picks)
                    {
                        var disp = g.Name; var i = 2;
                        while (used.Contains(disp)) disp = g.Name + " (" + i++ + ")";
                        used.Add(disp);
                        resolved.Add((disp, g.GroupId, 0L));
                    }
                    continue;
                }
                var parts = spec.Split('/', '\\').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
                if (parts.Count == 0) continue;
                WpsGroup? g2 = null;
                if (parts[0].All(char.IsDigit) && long.TryParse(parts[0], out var gid2))
                    g2 = _groups.FirstOrDefault(x => x.GroupId == gid2);
                g2 ??= _groups.FirstOrDefault(x => x.Name == parts[0]);
                g2 ??= _groups.FirstOrDefault(x => x.Name.Contains(parts[0]));
                if (g2 == null) throw new WpsException($"挂载根不存在：{spec}");
                long folder = 0;
                foreach (var part in parts.Skip(1))
                {
                    var e = (await ListDirAsync(g2.GroupId, folder)).FirstOrDefault(x => x.Name == part && x.IsDir);
                    if (e == null) throw new WpsException($"挂载根目录不存在：{spec}");
                    folder = e.Id;
                }
                var name = parts.Count > 1 ? parts[^1] : g2.Name;
                var d = name; var k = 2;
                while (used.Contains(d)) d = name + " (" + k++ + ")";
                used.Add(d);
                resolved.Add((d, g2.GroupId, folder));
            }
            lock (_lock) _multiResolved = resolved;
            return;
        }
        if (!_single || _rootFolderParts.Count == 0) { _rootFolderId = 0; return; }
        long parent = 0;
        foreach (var part in _rootFolderParts)
        {
            var e = (await ListDirAsync(_rootGid, parent)).FirstOrDefault(x => x.Name == part && x.IsDir);
            if (e == null) throw new WpsException($"挂载根目录不存在：{_rootRequest}");
            parent = e.Id;
        }
        _rootFolderId = parent;
    }

    private void SelectRoot()
    {
        _rootFolderParts.Clear();
        if (_multi) { _single = false; return; }
        if (_groups.Count == 0) { _single = false; _aggKind = "all"; return; }
        if (_rootRequest == "*") { _single = false; _aggKind = "all"; return; }
        if (_rootRequest == "personal") { _single = false; _aggKind = "personal"; return; }
        if (_rootRequest == "team") { _single = false; _aggKind = "team"; return; }
        // 根可以是"组名"或"组名/子目录/…"：首段选组，其余段在组内逐层定位目录
        var reqPath = _rootRequest.Split('/', '\\').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        var req = reqPath.Count > 0 ? reqPath[0] : "";
        _rootFolderParts.AddRange(reqPath.Skip(1));
        WpsGroup? chosen = null;
        if (req.Length > 0)
        {
            if (req.All(char.IsDigit) && long.TryParse(req, out var gid))
                chosen = _groups.FirstOrDefault(g => g.GroupId == gid);
            chosen ??= _groups.FirstOrDefault(g => g.Name == req);
            chosen ??= _groups.FirstOrDefault(g => g.Name.Contains(req));
        }
        chosen ??= _groups.FirstOrDefault(g => RootHints.Any(h => g.Name.Contains(h)));
        chosen ??= _groups[0];
        _single = true;
        _rootGid = chosen.GroupId;
        _rootName = _rootFolderParts.Count > 0 ? _rootFolderParts[^1] : chosen.Name;
    }

    // 同目录并发拉取合并：QQ/奶牛快传等并发创建/解析几十个同目录文件时，
    // 只发一次云端列表请求，其余等待同一结果（防止请求风暴触发 WPS 限流）
    private readonly Dictionary<(long, long), Task<List<FileInfoDto>>> _dirFlights = new();

    public Task<List<FileInfoDto>> ListDirAsync(long groupId, long parentId, bool force = false)
    {
        lock (_lock)
        {
            if (!force && _cache.TryGetValue((groupId, parentId), out var hit) &&
                Environment.TickCount64 / 1000.0 - hit.Ts <= _ttl)
                return Task.FromResult(FilterTombstoned(MergePending(groupId, parentId, hit.Entries)));
            if (_dirFlights.TryGetValue((groupId, parentId), out var flight)) return flight;
            flight = FetchDirAsync(groupId, parentId);
            _dirFlights[(groupId, parentId)] = flight;
            return flight;
        }
    }

    private async Task<List<FileInfoDto>> FetchDirAsync(long groupId, long parentId)
    {
        try
        {
            var entries = await _client.ListDirAsync(groupId, parentId);
            lock (_lock) _cache[(groupId, parentId)] = (Environment.TickCount64 / 1000.0, entries);
            return FilterTombstoned(MergePending(groupId, parentId, entries));
        }
        finally
        {
            lock (_lock) _dirFlights.Remove((groupId, parentId));
        }
    }

    /// <summary>注册一个正在后台上传的文件（目录列表会立即看到它）。</summary>
    public void AddPending(long gid, long pid, string name, long size, string tmpPath)
    {
        var entry = new FileInfoDto
        {
            GroupId = gid, ParentId = pid, Name = name, Size = size, Ftype = "file",
            Id = -Interlocked.Increment(ref _pendingIdSeq), // 负 Id 表示"上传中"
        };
        lock (_lock) _pending[(gid, pid, name)] = (entry, tmpPath);
    }

    public string? GetPendingTmp(long gid, long pid, string name)
    {
        lock (_lock) return _pending.TryGetValue((gid, pid, name), out var v) ? v.TmpPath : null;
    }

    public void RemovePending(long gid, long pid, string name)
    {
        lock (_lock) _pending.Remove((gid, pid, name));
    }

    /// <summary>聚合模式（root_group="*"）：根目录显示所有网盘。</summary>
    public bool IsAggregate => !_single;

    private List<FileInfoDto> MergePending(long gid, long pid, List<FileInfoDto> entries)
    {
        lock (_lock)
        {
            var keys = _pending.Where(kv => kv.Key.Gid == gid && kv.Key.Pid == pid).ToList();
            if (keys.Count == 0) return entries;
            var list = new List<FileInfoDto>(entries);
            foreach (var kv in keys)
            {
                var p = kv.Value.Entry;
                // 云端列表已出现该文件（真实 id）→ 收敛：移除 pending，用真实条目接管
                var real = list.FirstOrDefault(e => e.Name == p.Name && e.Id > 0);
                if (real != null) { _pending.Remove(kv.Key); continue; }
                // 云端尚未同步（WPS 列表最终一致延迟）：用 pending 条目顶住（Id 可能为上传完成后的真实 id）
                list.RemoveAll(e => e.Name == p.Name);
                list.Add(p);
            }
            return list;
        }
    }

    /// <summary>上传完成后回填真实 fileId（pending 条目保留，直到云端列表收敛确认）。</summary>
    public void UpdatePendingFileId(long gid, long pid, string name, long newId)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue((gid, pid, name), out var v))
            {
                var e = v.Entry;
                _pending[(gid, pid, name)] = (
                    new FileInfoDto
                    {
                        GroupId = e.GroupId, ParentId = e.ParentId, Id = newId,
                        Name = e.Name, Size = e.Size, Ftype = e.Ftype, Ctime = e.Ctime,
                        Mtime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    },
                    v.TmpPath);
            }
        }
    }

    public void Invalidate(long groupId, long parentId)
    {
        lock (_lock) _cache.Remove((groupId, parentId));
    }

    // ---- 删除墓碑 ----
    // WPS 云端列表是最终一致的：删除成功后短时间内重新列目录，已删文件可能仍在列表里，
    // Explorer 会再次对其发起删除 → "删除→失效→重列→复活→再删"死循环（CPU 空转、窗口卡死）。
    // 墓碑在 TTL 内把已删除的 fileId 从列表中过滤掉，直到云端列表收敛。
    private readonly Dictionary<long, DateTime> _deletedIds = new();
    public const int TombstoneTtlSec = 300;

    /// <summary>记录一个已从云端删除的 fileId（TombstoneTtlSec 内列表不再返回它）。</summary>
    public void AddTombstone(long fileId)
    {
        if (fileId <= 0) return;
        lock (_lock)
        {
            _deletedIds[fileId] = DateTime.UtcNow;
            var exp = DateTime.UtcNow.AddSeconds(-TombstoneTtlSec);
            foreach (var dead in _deletedIds.Where(kv => kv.Value < exp).Select(kv => kv.Key).ToList())
                _deletedIds.Remove(dead);
        }
    }

    private List<FileInfoDto> FilterTombstoned(List<FileInfoDto> entries)
    {
        lock (_lock)
        {
            if (_deletedIds.Count == 0) return entries;
            var exp = DateTime.UtcNow.AddSeconds(-TombstoneTtlSec);
            return entries.Where(e => !_deletedIds.TryGetValue(e.Id, out var ts) || ts < exp).ToList();
        }
    }

    private static FileInfoDto? Find(List<FileInfoDto> entries, string name)
        => entries.FirstOrDefault(e => e.Name == name);

    public async Task<DavNode?> ResolveAsync(string path)
    {
        await EnsureGroupsAsync();
        var parts = Split(path);
        if (_multi)
        {
            if (parts.Length == 0)
                return new DavNode { IsDir = true, IsVirtualRoot = true, Name = "WPS 云盘" };
            var r = _multiResolved.FirstOrDefault(x => string.Equals(x.Name, parts[0], StringComparison.OrdinalIgnoreCase));
            if (r.Name == null) return null;
            if (parts.Length == 1)
                return new DavNode { IsDir = true, GroupId = r.Gid, FileId = r.FolderId, ParentId = -1, Name = r.Name };
            long parent = r.FolderId;
            for (var i = 1; i < parts.Length; i++)
            {
                var e = Find(await ListDirAsync(r.Gid, parent), parts[i]);
                if (e == null) return null;
                var last = i == parts.Length - 1;
                if (e.IsDir)
                {
                    if (last) return new DavNode { IsDir = true, GroupId = r.Gid, FileId = e.Id, ParentId = parent, Name = e.Name, Mtime = e.Mtime, Ctime = e.Ctime };
                    parent = e.Id;
                }
                else
                {
                    if (!last) return null;
                    return new DavNode { IsDir = false, GroupId = r.Gid, FileId = e.Id, ParentId = parent, Name = e.Name, Size = e.Size, Mtime = e.Mtime, Ctime = e.Ctime };
                }
            }
            return null;
        }
        if (_single)
        {
            if (parts.Length == 0)
                return new DavNode { IsDir = true, GroupId = _rootGid, FileId = _rootFolderId, ParentId = -1, Name = _rootName };
            long parent = _rootFolderId;
            var cur = "";
            for (var i = 0; i < parts.Length; i++)
            {
                var e = Find(await ListDirAsync(_rootGid, parent), parts[i]);
                if (e == null) return null;
                cur += "/" + parts[i];
                var last = i == parts.Length - 1;
                if (e.IsDir)
                {
                    if (last) return new DavNode { IsDir = true, GroupId = _rootGid, FileId = e.Id, ParentId = parent, Name = e.Name, Mtime = e.Mtime, Ctime = e.Ctime };
                    parent = e.Id;
                }
                else
                {
                    if (!last) return null;
                    return new DavNode { IsDir = false, GroupId = _rootGid, FileId = e.Id, ParentId = parent, Name = e.Name, Size = e.Size, Mtime = e.Mtime, Ctime = e.Ctime };
                }
            }
            return null;
        }

        if (parts.Length == 0)
            return new DavNode { IsDir = true, IsVirtualRoot = true, Name = "WPS 云盘" };
        if (!_dirNames.TryGetValue(parts[0], out var g)) return null;
        if (parts.Length == 1)
            return new DavNode { IsDir = true, GroupId = g.GroupId, FileId = 0, ParentId = -1, Name = g.Name };
        long pid = 0;
        for (var i = 1; i < parts.Length; i++)
        {
            var e = Find(await ListDirAsync(g.GroupId, pid), parts[i]);
            if (e == null) return null;
            var last = i == parts.Length - 1;
            if (e.IsDir)
            {
                if (last) return new DavNode { IsDir = true, GroupId = g.GroupId, FileId = e.Id, ParentId = pid, Name = e.Name, Mtime = e.Mtime, Ctime = e.Ctime };
                pid = e.Id;
            }
            else
            {
                if (!last) return null;
                return new DavNode { IsDir = false, GroupId = g.GroupId, FileId = e.Id, ParentId = pid, Name = e.Name, Size = e.Size, Mtime = e.Mtime, Ctime = e.Ctime };
            }
        }
        return null;
    }

    public async Task<(long Gid, long ParentId, string Name)> ResolveDestAsync(string destPath)
    {
        await EnsureGroupsAsync();
        var parts = Split(destPath);
        if (parts.Length == 0) throw new DavException(409, "非法的目标路径");
        if (_single)
        {
            long parent = 0;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var e = Find(await ListDirAsync(_rootGid, parent), parts[i]);
                if (e == null || !e.IsDir) throw new DavException(409, "目标父目录不存在: " + parts[i]);
                parent = e.Id;
            }
            return (_rootGid, parent, parts[^1]);
        }
        if (!_dirNames.TryGetValue(parts[0], out var g)) throw new DavException(409, "目标文档库不存在: " + parts[0]);
        long pid = 0;
        for (var i = 1; i < parts.Length - 1; i++)
        {
            var e = Find(await ListDirAsync(g.GroupId, pid), parts[i]);
            if (e == null || !e.IsDir) throw new DavException(409, "目标父目录不存在: " + parts[i]);
            pid = e.Id;
        }
        return (g.GroupId, pid, parts[^1]);
    }

    public static string[] Split(string path)
        => path.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>全局传输限速（上行=上传队列，下行=下载），UI 可运行中调整。</summary>
public static class SpeedLimits
{
    public static readonly SpeedLimiter Upload = new();
    public static readonly SpeedLimiter Download = new();
}

/// <summary>全局令牌桶限速器（0 = 不限速）。</summary>
public sealed class SpeedLimiter
{
    private long _limit; // 字节/秒
    private double _tokens;
    private DateTime _lastRefill = DateTime.UtcNow;
    private readonly object _lock = new();

    public long Limit
    {
        get => Interlocked.Read(ref _limit);
        set
        {
            lock (_lock)
            {
                _limit = Math.Max(0, value);
                _tokens = 0;
                _lastRefill = DateTime.UtcNow;
            }
        }
    }

    public async Task WaitAsync(int bytes, CancellationToken ct = default)
    {
        var left = bytes;
        while (left > 0)
        {
            var limit = Interlocked.Read(ref _limit);
            if (limit <= 0) return;
            int grant;
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                _tokens = Math.Min(limit, _tokens + (now - _lastRefill).TotalSeconds * limit);
                _lastRefill = now;
                grant = (int)Math.Min(_tokens, left);
                _tokens -= grant;
            }
            left -= grant;
            if (left > 0) await Task.Delay(50, ct);
        }
    }
}

/// <summary>写入时按全局上行配额节流。</summary>
internal sealed class ThrottledWriteStream : Stream
{
    private readonly Stream _inner;
    private readonly SpeedLimiter _limiter;
    public ThrottledWriteStream(Stream inner, SpeedLimiter limiter) { _inner = inner; _limiter = limiter; }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length <= 0) return;
        await _limiter.WaitAsync(buffer.Length, ct);
        await _inner.WriteAsync(buffer, ct);
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() => _inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); }
}

/// <summary>读取时按全局下行配额节流。</summary>
internal sealed class ThrottledReadStream : Stream
{
    private readonly Stream _inner;
    private readonly SpeedLimiter _limiter;
    public ThrottledReadStream(Stream inner, SpeedLimiter limiter) { _inner = inner; _limiter = limiter; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await _inner.ReadAsync(buffer, ct);
        if (n > 0) await _limiter.WaitAsync(n, ct);
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() => _inner.Flush();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); }
}

/// <summary>
/// 异步上传队列：PUT 接收完立即返回，Worker 并发执行 create_update → ks3 上传 → commit。
/// 让资源管理器的串行 PUT 不再被 WPS 接口往返阻塞，多文件吞吐逼近网页版并发上传。
/// </summary>
public sealed class UploadQueue
{
    private sealed class WorkItem
    {
        public string TmpPath = "";
        public Hashes H = new();
        public long GroupId, ParentId;
        public string Name = "";
        public long? OverwriteFileId;
        public TaskCompletionSource<bool> Tcs = null!;
    }

    private readonly IWpsClient _client;
    private readonly DavTree _tree;
    private readonly Action<string> _log;
    private readonly SpeedLimiter? _up;
    private readonly Channel<WorkItem> _chan =
        Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions { SingleReader = false });
    private readonly Dictionary<(long Gid, long Pid, string Name), TaskCompletionSource<bool>> _active = new();
    private readonly object _lock = new();
    private long _pendingBytes;
    private int _outstanding;
    private volatile bool _stopped;

    /// <summary>排队上限（字节）：超过后 PUT 背压等待，防止 Temp 磁盘被吃满。</summary>
    public const long MaxPendingBytes = 1536L << 20;

    /// <summary>workers：每盘上传并发数。3 盘 × 3 = 9 个并发上传连接——
    /// 之前 6/盘（18 并发）在批量上传时会饿死列目录 API（Explorer 目录切换卡死）并触发 CDN 并发限流。</summary>
    public UploadQueue(IWpsClient client, DavTree tree, Action<string>? log, SpeedLimiter? upLimiter = null,
        int workers = 3, int deleteTimeoutSec = 300)
    {
        _client = client;
        _tree = tree;
        _log = log ?? (_ => { });
        _up = upLimiter ?? SpeedLimits.Upload;
        _deleteTimeoutSec = deleteTimeoutSec <= 0 ? 300 : deleteTimeoutSec;
        for (var i = 0; i < workers; i++) _ = Task.Run(WorkerLoopAsync);
        _ = Task.Run(DeleteLoopAsync);
    }

    private readonly int _deleteTimeoutSec;

    public long PendingBytes => Interlocked.Read(ref _pendingBytes);
    public bool IsStopped => _stopped;

    /// <summary>排队量超过上限时阻塞 PUT（背压），上限 60 秒后放行降级。</summary>
    public async Task WaitSlotAsync(long bytes, int timeoutSec = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (!_stopped && Interlocked.Read(ref _pendingBytes) + bytes > MaxPendingBytes &&
               DateTime.UtcNow < deadline)
            await Task.Delay(200);
    }

    /// <summary>等待同名文件的后台上传完成（返回是否成功；无排队任务返回 false）。</summary>
    public Task<bool> WaitPendingAsync(long gid, long pid, string name)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_lock) _active.TryGetValue((gid, pid, name), out tcs);
        return tcs?.Task ?? Task.FromResult(false);
    }

    public bool Enqueue(string tmpPath, Hashes hashes, long gid, long pid, string name, long? overwriteFileId)
    {
        if (_stopped) return false;
        var item = new WorkItem
        {
            TmpPath = tmpPath, H = hashes, GroupId = gid, ParentId = pid,
            Name = name, OverwriteFileId = overwriteFileId,
            Tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        Interlocked.Add(ref _pendingBytes, hashes.Size);
        Interlocked.Increment(ref _outstanding);
        lock (_lock) _active[(gid, pid, name)] = item.Tcs;
        if (!_chan.Writer.TryWrite(item))
        {
            lock (_lock) _active.Remove((gid, pid, name));
            Interlocked.Add(ref _pendingBytes, -hashes.Size);
            Interlocked.Decrement(ref _outstanding);
            return false;
        }
        return true;
    }

    /// <summary>停止接收并等待排队任务完成，返回未完成字节数。</summary>
    public async Task<long> StopAsync(TimeSpan maxWait)
    {
        _stopped = true;
        _chan.Writer.TryComplete();
        _delChan.Writer.TryComplete();
        var deadline = DateTime.UtcNow + maxWait;
        while ((Volatile.Read(ref _outstanding) > 0 || Volatile.Read(ref _delOutstanding) > 0) &&
               DateTime.UtcNow < deadline)
            await Task.Delay(150);
        return Interlocked.Read(ref _pendingBytes);
    }

    private readonly Channel<(long Gid, long Fid, long ParentId, bool IsDir)> _delChan =
        Channel.CreateUnbounded<(long, long, long, bool)>(new UnboundedChannelOptions { SingleReader = true });
    private int _delOutstanding;

    /// <summary>后台删除：Explorer 移入回收站的 Rename 立即返回，云端删除异步执行（退出前统一等待）。</summary>
    public void EnqueueDelete(long gid, long fid, long parentId, bool isDir)
    {
        Interlocked.Increment(ref _delOutstanding);
        _delChan.Writer.TryWrite((gid, fid, parentId, isDir));
    }

    private async Task DeleteLoopAsync()
    {
        await foreach (var it in _delChan.Reader.ReadAllAsync())
        {
            try
            {
                // 后台删除也带硬超时，防止队列被一次卡死的删除永久堵住；
                // 默认 300s 给大目录递归删除留足余量（每秒约 2-4 次云端调用），可在设置中调整
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_deleteTimeoutSec));
                await _client.DeleteTreeAsync(it.Gid, it.Fid, it.IsDir, cts.Token);
                _tree.AddTombstone(it.Fid);
                _tree.Invalidate(it.Gid, it.ParentId);
            }
            catch (OperationCanceledException)
            {
                _log($"⏱ 后台删除超时（{_deleteTimeoutSec}s）放弃：gid={it.Gid} fid={it.Fid}");
            }
            catch (Exception ex)
            {
                _log("⚠ 后台删除失败：" + ex.Message);
            }
            Interlocked.Decrement(ref _delOutstanding);
        }
    }

    private static string FmtSize(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):F2} GB"
        : b >= 1 << 20 ? $"{b / (double)(1 << 20):F1} MB"
        : b >= 1 << 10 ? $"{b / (double)(1 << 10):F0} KB" : $"{b} B";

    private async Task WorkerLoopAsync()
    {
        await foreach (var it in _chan.Reader.ReadAllAsync())
        {
            bool ok;
            string err = "";
            FileInfoDto? dto = null;
            // 上传状态可见化：Explorer 的"复制完成"只代表写入本地暂存并入队，
            // 真正的云端上传在后台进行（大文件要几分钟）——没有这两行日志完全不可见。
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _log($"📤 上传中：{it.Name}（{FmtSize(it.H.Size)}）");
            Exception? uploadEx = null;
            try
            {
                await using var fs = File.OpenRead(it.TmpPath);
                Stream body = fs;
                if (_up is { Limit: > 0 }) body = new ThrottledWriteStream(fs, _up);
                await using var _b = body;
                dto = await _client.UploadAsync(it.GroupId, it.ParentId, it.Name, body, it.H, it.OverwriteFileId);
                ok = true;
            }
            catch (Exception ex)
            {
                ok = false;
                err = ex.Message;
                uploadEx = ex;
            }

            Interlocked.Add(ref _pendingBytes, -it.H.Size);
            Interlocked.Decrement(ref _outstanding);
            if (ok)
            {
                _log($"✅ 上传完成：{it.Name}，{FmtSize(it.H.Size)}，耗时 {sw.Elapsed.TotalSeconds:F0} 秒");
                // 关键：保留 pending 条目并回填真实 fileId——WPS 列表有最终一致延迟，
                // 立即 Invalidate 会让文件"消失"（列表里暂时没有），删除/读取都会失败。
                // pending 条目在 ListDir 收敛（云端列表出现同名）时自动移除。
                if (dto != null && dto.Id > 0)
                    _tree.UpdatePendingFileId(it.GroupId, it.ParentId, it.Name, dto.Id);
            }
            else
            {
                // 失败：保留 pending（挂载盘里文件仍可见、可读 tmp），数据未丢，日志提示
                if (uploadEx is WpsException w && w.Status == 403)
                {
                    _log("⚠ 上传失败 " + it.Name + "：云端拒绝（HTTP 403）。");
                    _log("   云端详情：" + w.Message);
                    _log("   常见原因：该群未开放成员上传权限（群设置→成员权限）、账号未加入该群、或企业外部访客受限。文件暂存本地未丢失。");
                }
                else
                {
                    _log("⚠ 上传失败 " + it.Name + "：" + err + "（文件暂存本地，稍后重试复制）");
                }
            }
            lock (_lock) _active.Remove((it.GroupId, it.ParentId, it.Name));
            it.Tcs.TrySetResult(ok);
            if (ok) { try { File.Delete(it.TmpPath); } catch { } }
        }
    }
}

/// <summary>基于 HttpListener 的极简 WebDAV 服务器（零第三方依赖）。</summary>
public sealed class WebDavServer
{
    private static readonly XNamespace D = "DAV:";

    private readonly HttpListener _listener = new();
    private readonly DavTree _tree;
    private readonly IWpsClient _client;
    private readonly AppConfig _cfg;
    private readonly UploadQueue _queue;
    private CancellationTokenSource? _cts;

    public string Prefix { get; }

    /// <summary>服务端错误回调（推送到 UI 日志页，便于定位上传/下载失败真因）。</summary>
    public Action<string>? OnError { get; set; }

    private readonly bool _ownsQueue;

    public WebDavServer(AppConfig cfg, IWpsClient client, DavTree tree, UploadQueue? sharedQueue = null)
    {
        _cfg = cfg;
        _client = client;
        _tree = tree;
        _queue = sharedQueue ?? new UploadQueue(client, tree, s => OnError?.Invoke(s));
        _ownsQueue = sharedQueue == null;
        Prefix = $"http://{cfg.Host}:{cfg.Port}/";
        _listener.Prefixes.Add(Prefix);
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener.Start();
        _ = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _ = _queue.StopAsync(TimeSpan.Zero);
        try { _listener.Stop(); } catch { }
        _cts?.Cancel();
    }

    /// <summary>停止服务并等待后台剩余上传完成（返回未同步字节数，0=全部完成）。</summary>
    public async Task<long> StopAsync(TimeSpan maxWait)
    {
        var pending = _ownsQueue ? await _queue.StopAsync(maxWait) : _queue.PendingBytes;
        try { _listener.Stop(); } catch { }
        _cts?.Cancel();
        return pending;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(ctx); }
                catch { try { ctx.Response.Abort(); } catch { } }
            }, ct);
        }
    }

    // ---------------------------- helpers ---------------------------- //

    private static async Task DrainAsync(HttpListenerRequest req)
    {
        try
        {
            var buf = new byte[8192];
            var stream = req.InputStream;
            while (await stream.ReadAsync(buf) > 0) { }
        }
        catch { }
    }

    private static string GetPath(HttpListenerRequest req)
    {
        var raw = req.RawUrl ?? "/";
        var q = raw.IndexOf('?');
        var p = q >= 0 ? raw[..q] : raw;
        var path = Uri.UnescapeDataString(p);
        return path.StartsWith('/') ? path : "/" + path;
    }

    private static string GetDestination(HttpListenerRequest req)
    {
        var dest = req.Headers["Destination"];
        if (string.IsNullOrEmpty(dest)) throw new DavException(400, "缺少 Destination 头");
        if (Uri.TryCreate(dest, UriKind.Absolute, out var uri))
        {
            var p = Uri.UnescapeDataString(uri.AbsolutePath);
            return p.StartsWith('/') ? p : "/" + p;
        }
        var p2 = Uri.UnescapeDataString(dest);
        return p2.StartsWith('/') ? p2 : "/" + p2;
    }

    private static string ParentOf(string path)
    {
        var idx = path.TrimEnd('/').LastIndexOf('/');
        return idx <= 0 ? "/" : path[..idx];
    }

    private static string NameOf(string path)
        => path.TrimEnd('/').Split('/').LastOrDefault() ?? "";

    private static string Href(string path, bool isDir)
    {
        var parts = DavTree.Split(path);
        var href = "/" + string.Join("/", parts.Select(Uri.EscapeDataString));
        if (isDir && !href.EndsWith('/')) href += "/";
        return href.Length == 0 ? "/" : href;
    }

    private static string GuessMime(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext switch
        {
            ".txt" => "text/plain",
            ".htm" or ".html" => "text/html",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".pdf" => "application/pdf",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".mp4" => "video/mp4",
            ".mp3" => "audio/mpeg",
            ".zip" => "application/zip",
            _ => "application/octet-stream",
        };
    }

    private static string Rfc1123(long epochSeconds)
    {
        var dt = epochSeconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(NormalizeEpoch(epochSeconds))
            : DateTimeOffset.UtcNow;
        return dt.ToString("r");
    }

    private static string Iso8601(long epochSeconds)
    {
        var dt = epochSeconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(NormalizeEpoch(epochSeconds))
            : DateTimeOffset.UtcNow;
        return dt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
    }

    private static long NormalizeEpoch(long v) => v > 10_000_000_000 ? v / 1000 : v;

    private bool CheckAuth(HttpListenerRequest req)
    {
        var h = req.Headers["Authorization"];
        if (string.IsNullOrEmpty(h) || !h.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var s = Encoding.UTF8.GetString(Convert.FromBase64String(h[6..].Trim()));
            var i = s.IndexOf(':');
            return i >= 0 && s[..i] == _cfg.DavUser && s[(i + 1)..] == _cfg.DavPassword;
        }
        catch { return false; }
    }

    private static async Task SendStatusAsync(HttpListenerContext ctx, int status, string message)
    {
        var resp = ctx.Response;
        try
        {
            resp.StatusCode = status;
            var body = Encoding.UTF8.GetBytes(message ?? "");
            resp.ContentType = "text/plain; charset=utf-8";
            resp.ContentLength64 = body.Length;
            await resp.OutputStream.WriteAsync(body);
        }
        catch { }
        finally { try { resp.Close(); } catch { } }
    }

    private static async Task SendBytesAsync(HttpListenerContext ctx, int status, string contentType, byte[] body, Dictionary<string, string>? extra = null)
    {
        var resp = ctx.Response;
        resp.StatusCode = status;
        resp.ContentType = contentType;
        resp.ContentLength64 = body.Length;
        if (extra != null) foreach (var kv in extra) resp.Headers[kv.Key] = kv.Value;
        await resp.OutputStream.WriteAsync(body);
        resp.Close();
    }

    // ---------------------------- handler ---------------------------- //

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var method = req.HttpMethod.ToUpperInvariant();
        try
        {
            if (method == "OPTIONS")
            {
                await DrainAsync(req);
                await SendBytesAsync(ctx, 200, "text/plain", [], new Dictionary<string, string>
                {
                    ["DAV"] = "1,2",
                    ["MS-Author-Via"] = "DAV",
                    ["Allow"] = "OPTIONS,GET,HEAD,PUT,DELETE,PROPFIND,PROPPATCH,MKCOL,MOVE,COPY,LOCK,UNLOCK",
                });
                return;
            }

            if (!CheckAuth(req))
            {
                await DrainAsync(req);
                ctx.Response.Headers["WWW-Authenticate"] = "Basic realm=\"WpsMount\"";
                await SendStatusAsync(ctx, 401, "需要登录");
                return;
            }

            switch (method)
            {
                case "PROPFIND": await HandlePropfindAsync(ctx); break;
                case "GET": await HandleGetAsync(ctx, false); break;
                case "HEAD": await HandleGetAsync(ctx, true); break;
                case "PUT": await HandlePutAsync(ctx); break;
                case "MKCOL": await HandleMkcolAsync(ctx); break;
                case "DELETE": await HandleDeleteAsync(ctx); break;
                case "MOVE": await HandleMoveCopyAsync(ctx, true); break;
                case "COPY": await HandleMoveCopyAsync(ctx, false); break;
                case "LOCK": await HandleLockAsync(ctx); break;
                case "UNLOCK": await DrainAsync(req); await SendStatusAsync(ctx, 204, ""); break;
                case "PROPPATCH": await HandleProppatchAsync(ctx); break;
                default:
                    await DrainAsync(req);
                    await SendStatusAsync(ctx, 405, "方法不支持");
                    break;
            }
        }
        catch (DavException de)
        {
            await DrainAsync(req);
            OnError?.Invoke($"{method} {GetPath(req)} -> {de.Status}: {de.Message}");
            await SendStatusAsync(ctx, de.Status, de.Message);
        }
        catch (Exception ex)
        {
            await DrainAsync(req);
            OnError?.Invoke($"{method} {GetPath(req)} -> 500: {ex.GetType().Name}: {ex.Message}");
            await SendStatusAsync(ctx, 500, "服务器错误: " + ex.Message);
        }
    }

    private static XElement PropResponse(string href, DavNode n)
    {
        var prop = new List<object>
        {
            new XElement(D + "displayname", n.Name),
            n.IsDir
                ? new XElement(D + "resourcetype", new XElement(D + "collection"))
                : new XElement(D + "resourcetype"),
            new XElement(D + "getlastmodified", Rfc1123(n.Mtime)),
            new XElement(D + "creationdate", Iso8601(n.Ctime)),
            new XElement(D + "supportedlock",
                new XElement(D + "lockentry",
                    new XElement(D + "lockscope", new XElement(D + "exclusive")),
                    new XElement(D + "locktype", new XElement(D + "write"))),
                new XElement(D + "lockentry",
                    new XElement(D + "lockscope", new XElement(D + "shared")),
                    new XElement(D + "locktype", new XElement(D + "write")))),
            new XElement(D + "lockdiscovery"),
        };
        if (!n.IsDir)
        {
            prop.Add(new XElement(D + "getcontentlength", n.Size));
            prop.Add(new XElement(D + "getcontenttype", GuessMime(n.Name)));
        }
        return new XElement(D + "response",
            new XElement(D + "href", href),
            new XElement(D + "propstat",
                new XElement(D + "prop", prop),
                new XElement(D + "status", "HTTP/1.1 200 OK")));
    }

    /// <summary>
    /// 目录浏览后后台预热文件下载直链（60 秒防抖）。
    /// 用户真正复制/打开文件时 GET 命中缓存，省一次 WPS API 往返，下载立即开始。
    /// </summary>
    private void PrefetchDownloads(long gid, long pid, List<FileInfoDto> entries)
    {
        var now = DateTime.UtcNow;
        lock (_prefetchLock)
        {
            if (_prefetchTs.TryGetValue((gid, pid), out var t) && (now - t).TotalSeconds < 60) return;
            _prefetchTs[(gid, pid)] = now;
        }
        _ = Task.Run(async () =>
        {
            foreach (var e in entries)
            {
                if (e.IsDir || e.Id <= 0) continue;
                try { await _client.GetDownloadUrlAsync(gid, e.Id); } catch { }
            }
        });
    }

    private readonly object _prefetchLock = new();
    private readonly Dictionary<(long, long), DateTime> _prefetchTs = new();

    private async Task HandlePropfindAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        await DrainAsync(req);
        var path = GetPath(req);
        var depth = req.Headers["Depth"] ?? "1";
        var node = await _tree.ResolveAsync(path);
        if (node == null) { await SendStatusAsync(ctx, 404, "Not Found"); return; }

        var responses = new List<XElement> { PropResponse(Href(path, node.IsDir), node) };
        if (depth != "0" && node.IsDir)
        {
            async Task CollectAsync(DavNode dir, int depthLeft, string basePath)
            {
                if (depthLeft <= 0) return;
                var entries = dir.IsVirtualRoot
                    ? await _tree.ListRootAsync()
                    : await _tree.ListDirAsync(dir.GroupId, dir.FileId);
                if (!dir.IsVirtualRoot) PrefetchDownloads(dir.GroupId, dir.FileId, entries);
                foreach (var e in entries)
                {
                    var childPath = basePath.TrimEnd('/') + "/" + e.Name;
                    var child = new DavNode
                    {
                        IsDir = e.IsDir,
                        GroupId = e.GroupId,
                        FileId = e.Id,
                        ParentId = e.ParentId,
                        Name = e.Name,
                        Size = e.Size,
                        Mtime = e.Mtime,
                        Ctime = e.Ctime,
                    };
                    responses.Add(PropResponse(Href(childPath, child.IsDir), child));
                    if (child.IsDir && depth == "infinity") await CollectAsync(child, depthLeft - 1, childPath);
                }
            }
            await CollectAsync(node, depth == "infinity" ? 5 : 1, path.TrimEnd('/') == "" ? "" : path);
        }

        var xml = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XElement(D + "multistatus", responses));
        var body = Encoding.UTF8.GetBytes(xml.Declaration + Environment.NewLine + xml);
        await SendBytesAsync(ctx, 207, "text/xml; charset=utf-8", body);
    }

    private async Task HandleGetAsync(HttpListenerContext ctx, bool headOnly)
    {
        var req = ctx.Request;
        await DrainAsync(req);
        var path = GetPath(req);
        var node = await _tree.ResolveAsync(path);
        if (node == null) { await SendStatusAsync(ctx, 404, "Not Found"); return; }

        // 上传中的文件（后台上传未完成）：直接从本地暂存文件读，保证"复制完立即可读"
        if (!node.IsDir && node.FileId < 0)
        {
            var tmp = _tree.GetPendingTmp(node.GroupId, node.ParentId, node.Name);
            if (tmp == null || !File.Exists(tmp)) { await SendStatusAsync(ctx, 404, "Not Found"); return; }
            var presp = ctx.Response;
            presp.StatusCode = 200;
            presp.ContentType = GuessMime(node.Name);
            presp.Headers["Accept-Ranges"] = "none";
            presp.ContentLength64 = node.Size;
            try
            {
                await using var fs = File.OpenRead(tmp);
                var buffer = new byte[256 * 1024];
                int read;
                while ((read = await fs.ReadAsync(buffer)) > 0)
                    await presp.OutputStream.WriteAsync(buffer.AsMemory(0, read));
            }
            finally { try { presp.Close(); } catch { } }
            return;
        }

        var resp = ctx.Response;
        resp.StatusCode = 200;
        if (node.IsDir)
        {
            var names = node.IsVirtualRoot
                ? await _tree.ListRootAsync()
                : await _tree.ListDirAsync(node.GroupId, node.FileId);
            var html = "<html><body><h1>" + WebUtility.HtmlEncode(node.Name) + "</h1><ul>" +
                       string.Join("", names.Select(e => "<li>" + WebUtility.HtmlEncode(e.Name) + (e.IsDir ? "/" : "") + "</li>")) +
                       "</ul></body></html>";
            var body = Encoding.UTF8.GetBytes(html);
            resp.ContentType = "text/html; charset=utf-8";
            resp.ContentLength64 = body.Length;
            if (!headOnly) await resp.OutputStream.WriteAsync(body);
            resp.Close();
            return;
        }

        resp.ContentType = GuessMime(node.Name);
        resp.Headers["Accept-Ranges"] = "none";
        if (headOnly)
        {
            resp.ContentLength64 = node.Size;
            resp.Close();
            return;
        }
        resp.ContentLength64 = node.Size;
        try
        {
            await using var src = await _client.OpenDownloadAsync(node.GroupId, node.FileId);
            var buffered = SpeedLimits.Download.Limit > 0 ? new ThrottledReadStream(src, SpeedLimits.Download) : src;
            await using var _s = buffered;
            var buffer = new byte[256 * 1024];
            int read;
            while ((read = await buffered.ReadAsync(buffer)) > 0)
                await resp.OutputStream.WriteAsync(buffer.AsMemory(0, read));
        }
        finally { try { resp.Close(); } catch { } }
    }

    private async Task HandlePutAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var path = GetPath(req);
        var parentNode = await _tree.ResolveAsync(ParentOf(path));
        if (parentNode == null || !parentNode.IsDir)
        {
            await DrainAsync(req);
            throw new DavException(409, "PUT 的父目录必须是已存在的目录");
        }
        if (parentNode.IsVirtualRoot)
        {
            await DrainAsync(req);
            throw new DavException(403, "根目录是所有网盘的总入口，请进入某个网盘（如「团队文档」）后再上传");
        }
        var existing = await _tree.ResolveAsync(path);
        if (existing is { IsDir: true }) { await DrainAsync(req); throw new DavException(405, "不能 PUT 到目录"); }

        var gid = parentNode.GroupId;
        var pid = parentNode.FileId;
        var name = NameOf(path);
        var overwrite = existing is { IsDir: false } ? existing.FileId : (long?)null;

            var tmp = Path.Combine(_cfg.CacheRoot, "wpsmount-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            // 接收请求体：边写临时文件边算哈希（1MB 缓冲，一遍完成，省一次全量读盘）
            Hashes hashes;
            await using (var fs = File.Create(tmp, 1 << 20))
            await using (var tee = new HashingWriteStream(fs))
            {
                await req.InputStream.CopyToAsync(tee, 1 << 20);
                hashes = tee.ToHashes();
            }

            // 排队量过大时背压等待；等同名旧任务完成，避免暂存文件竞态
            await _queue.WaitSlotAsync(hashes.Size);
            await _queue.WaitPendingAsync(gid, pid, name);
            var oldTmp = _tree.GetPendingTmp(gid, pid, name);
            if (oldTmp != null) { try { File.Delete(oldTmp); } catch { } }
            _tree.AddPending(gid, pid, name, hashes.Size, tmp);

            if (!_queue.Enqueue(tmp, hashes, gid, pid, name, overwrite))
            {
                // 队列已停止（正在停服）：同步上传兜底，保证数据不丢
                _tree.RemovePending(gid, pid, name);
                await using var fs2 = File.OpenRead(tmp);
                await _client.UploadAsync(gid, pid, name, fs2, hashes, overwrite);
                _tree.Invalidate(gid, pid);
                try { File.Delete(tmp); } catch { }
            }
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }

        _tree.Invalidate(parentNode.GroupId, parentNode.FileId);
        await SendStatusAsync(ctx, existing == null ? 201 : 204, "");
    }

    /// <summary>接收 PUT 请求体时同步写文件并计算 sha1/sha256/md5（单遍完成）。</summary>
    private sealed class HashingWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly System.Security.Cryptography.IncrementalHash _sha1 =
            System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA1);
        private readonly System.Security.Cryptography.IncrementalHash _sha256 =
            System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        private readonly System.Security.Cryptography.IncrementalHash _md5 =
            System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.MD5);
        private long _size;

        public HashingWriteStream(Stream inner) => _inner = inner;

        public Hashes ToHashes() => new()
        {
            Sha1 = Convert.ToHexString(_sha1.GetHashAndReset()).ToLowerInvariant(),
            Sha256 = Convert.ToHexString(_sha256.GetHashAndReset()).ToLowerInvariant(),
            Md5 = Convert.ToHexString(_md5.GetHashAndReset()).ToLowerInvariant(),
            Size = _size,
        };

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length <= 0) return;
            await _inner.WriteAsync(buffer, ct);
            _sha1.AppendData(buffer.Span);
            _sha256.AppendData(buffer.Span);
            _md5.AppendData(buffer.Span);
            _size += buffer.Length;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _size;
        public override long Position { get => _size; set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); }
    }

    private async Task HandleMkcolAsync(HttpListenerContext ctx)
    {
        await DrainAsync(ctx.Request);
        var path = GetPath(ctx.Request);
        var parentNode = await _tree.ResolveAsync(ParentOf(path));
        if (parentNode == null || !parentNode.IsDir) throw new DavException(409, "父目录必须是已存在的目录");
        if (parentNode.IsVirtualRoot) throw new DavException(403, "根目录是所有网盘的总入口，请进入某个网盘后再新建文件夹");
        if (await _tree.ResolveAsync(path) != null) throw new DavException(405, "目标已存在");
        await _client.MkdirAsync(parentNode.GroupId, parentNode.FileId, NameOf(path));
        _tree.Invalidate(parentNode.GroupId, parentNode.FileId);
        await SendStatusAsync(ctx, 201, "");
    }

    /// <summary>
    /// 处理"上传中"节点：等待后台完成并重新解析为云端真实节点。
    /// 后台上传失败时清掉 pending 与暂存文件并返回 null（数据从未上云，等效不存在）。
    /// </summary>
    private async Task<DavNode?> SettlePendingAsync(DavNode node, string path)
    {
        if (node.IsDir || node.FileId >= 0) return node;
        var ok = await _queue.WaitPendingAsync(node.GroupId, node.ParentId, node.Name);
        // 上传刚完成，父目录缓存可能还是"上传前"的旧列表（ttl=0 时同毫秒写入的缓存也会命中），
        // 先失效再重解析，确保 pending 与云端真实条目收敛，避免"幽灵 pending"以旧名字残留。
        _tree.Invalidate(node.GroupId, node.ParentId);
        var fresh = await _tree.ResolveAsync(path);
        if (ok && fresh != null && fresh.FileId >= 0) return fresh;
        if (!ok)
        {
            // TOCTOU：上传可能恰在查询 _active 之后、等待之前完成（此时 WaitPendingAsync 误报失败）。
            // 云端已有真实文件则按真实文件处理，避免误判"上传失败"而清掉 pending/暂存。
            if (fresh != null && fresh.FileId >= 0) return fresh;
            var tmp = _tree.GetPendingTmp(node.GroupId, node.ParentId, node.Name);
            _tree.RemovePending(node.GroupId, node.ParentId, node.Name);
            if (tmp != null) { try { File.Delete(tmp); } catch { } }
        }
        return null;
    }

    private async Task HandleDeleteAsync(HttpListenerContext ctx)
    {
        await DrainAsync(ctx.Request);
        var path = GetPath(ctx.Request);
        var node = await _tree.ResolveAsync(path);
        if (node == null) { await SendStatusAsync(ctx, 404, "Not Found"); return; }
        node = await SettlePendingAsync(node, path);
        if (node == null) { await SendStatusAsync(ctx, 204, ""); return; } // 仅本地暂存，直接视为已删
        if (node.IsDir && (node.IsVirtualRoot || node.FileId == 0))
            throw new DavException(403, "不能删除网盘根目录");
        await _client.DeleteTreeAsync(node.GroupId, node.FileId, node.IsDir);
        _tree.AddTombstone(node.FileId);

        var parentNode = await _tree.ResolveAsync(ParentOf(path));
        if (parentNode != null) _tree.Invalidate(parentNode.GroupId, parentNode.FileId);
        _tree.Invalidate(node.GroupId, node.FileId);
        await SendStatusAsync(ctx, 204, "");
    }

    private async Task HandleMoveCopyAsync(HttpListenerContext ctx, bool isMove)
    {
        var req = ctx.Request;
        var srcPath = GetPath(req);
        var src = await _tree.ResolveAsync(srcPath);
        if (src == null || src.IsVirtualRoot) { await DrainAsync(req); throw new DavException(404, "Not Found"); }
        src = await SettlePendingAsync(src, srcPath);
        if (src == null) { await DrainAsync(req); throw new DavException(404, "Not Found"); }

        var destPath = GetDestination(req);
        var (gid, parentId, destName) = await _tree.ResolveDestAsync(destPath);
        var destExists = await _tree.ResolveAsync(destPath);
        if (destExists != null && destExists.IsVirtualRoot) throw new DavException(403, "非法目标");
        if (destExists != null)
        {
            if (req.Headers["Overwrite"] == "F") throw new DavException(412, "目标已存在且 Overwrite=F");
            destExists = await SettlePendingAsync(destExists, destPath);
            if (destExists != null)
            {
                await _client.DeleteAsync(destExists.GroupId, destExists.FileId);
                _tree.Invalidate(destExists.GroupId, destExists.FileId);
            }
        }

        var srcParent = await _tree.ResolveAsync(ParentOf(srcPath));
        var sameParent = src.IsDir
            ? gid == src.GroupId && parentId == src.FileId
            : gid == src.GroupId && parentId == src.ParentId;

        if (sameParent)
        {
            if (destName != src.Name) await _client.RenameAsync(src.GroupId, src.FileId, destName);
        }
        else
        {
            await _client.MoveAsync(src.GroupId, src.FileId, gid, parentId);
            if (destName != src.Name) await _client.RenameAsync(gid, src.FileId, destName);
        }
        if (isMove)
        {
            // 移动/重命名后，旧名字的 pending 条目永远无法与云端列表收敛（云端已是新名字/新位置），
            // 不移除会以旧名字"复活"成幽灵条目（GET 旧路径仍返回 200）。
            _tree.RemovePending(src.GroupId, src.ParentId, src.Name);
        }
        if (!isMove && !sameParent)
        {
            // COPY：服务端复制后若目标名不同，尝试把拷贝改名
            if (destName != src.Name)
            {
                try
                {
                    var entries = await _tree.ListDirAsync(gid, parentId, force: true);
                    var candidate = entries.LastOrDefault(e => e.Name == src.Name);
                    if (candidate != null) await _client.RenameAsync(gid, candidate.Id, destName);
                }
                catch { }
            }
        }
        else if (!isMove && sameParent && destName == src.Name)
        {
            // 同目录同名 COPY：WPS 会生成副本
        }

        if (srcParent != null) _tree.Invalidate(srcParent.GroupId, srcParent.FileId);
        _tree.Invalidate(gid, parentId);
        await SendStatusAsync(ctx, destExists == null ? 201 : 204, "");
    }

    private async Task HandleLockAsync(HttpListenerContext ctx)
    {
        await DrainAsync(ctx.Request);
        var path = GetPath(ctx.Request);
        var token = "opaquelocktoken:wpsmount-" + Guid.NewGuid().ToString("N");
        var xml = new XElement(D + "prop",
            new XElement(D + "lockdiscovery",
                new XElement(D + "activelock",
                    new XElement(D + "locktype", new XElement(D + "write")),
                    new XElement(D + "lockscope", new XElement(D + "exclusive")),
                    new XElement(D + "depth", "0"),
                    new XElement(D + "timeout", "Second-3600"),
                    new XElement(D + "locktoken", new XElement(D + "href", token)),
                    new XElement(D + "lockroot", new XElement(D + "href", Href(path, false))))));
        var body = Encoding.UTF8.GetBytes(new XDocument(xml).ToString());
        ctx.Response.Headers["Lock-Token"] = "<" + token + ">";
        await SendBytesAsync(ctx, 200, "text/xml; charset=utf-8", body);
    }

    private async Task HandleProppatchAsync(HttpListenerContext ctx)
    {
        await DrainAsync(ctx.Request);
        var path = GetPath(ctx.Request);
        var node = await _tree.ResolveAsync(path);
        if (node == null) { await SendStatusAsync(ctx, 404, "Not Found"); return; }
        var xml = new XElement(D + "multistatus",
            new XElement(D + "response",
                new XElement(D + "href", Href(path, node.IsDir)),
                new XElement(D + "propstat",
                    new XElement(D + "prop"),
                    new XElement(D + "status", "HTTP/1.1 200 OK"))));
        var body = Encoding.UTF8.GetBytes(new XDocument(xml).ToString());
        await SendBytesAsync(ctx, 207, "text/xml; charset=utf-8", body);
    }
}
