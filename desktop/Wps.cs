using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WpsMount;

public sealed class WpsException : Exception
{
    public int Status { get; }
    public WpsException(string message, int status = 0) : base(message) => Status = status;
}

public sealed class WpsGroup
{
    public long GroupId { get; init; }
    public string Name { get; init; } = "";
    /// <summary>personal=个人空间（我的企业文档/自动备份/我的云文档）；team=团队/知识库群组</summary>
    public string Kind { get; init; } = "team";
}

public sealed class FileInfoDto
{
    public long GroupId { get; set; }
    public long ParentId { get; set; }
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string Ftype { get; set; } = "file";
    public long Ctime { get; set; }
    public long Mtime { get; set; }
    public bool IsDir => Ftype == "folder";
}

public sealed class Hashes
{
    public string Sha1 = "", Sha256 = "", Md5 = "";
    public long Size;
}

public sealed class LoginInfo
{
    public long UserId { get; init; }
    public long CompanyId { get; init; }
}

public interface IWpsClient
{
    Task<LoginInfo> CheckLoginAsync();
    Task<List<WpsGroup>> ListGroupsAsync();
    Task<List<FileInfoDto>> ListDirAsync(long groupId, long parentId);
    Task<string> GetDownloadUrlAsync(long groupId, long fileId, bool forceNew = false);
    Task<Stream> OpenDownloadAsync(long groupId, long fileId, long? offset = null, string? url = null);
    Task<List<string>> GetDownloadUrlsAsync(long groupId, long fileId, int count);
    Task<List<string>> ProbeTeamSpacesAsync();
    Task RefreshQuotaAsync();
    (long Total, long Used) GetQuotaSnapshot();
    Task<long> MkdirAsync(long groupId, long parentId, string name);
    Task RenameAsync(long groupId, long fileId, string newName);
    Task MoveAsync(long srcGroupId, long fileId, long dstGroupId, long dstParentId);
    Task CopyAsync(long srcGroupId, long fileId, long dstGroupId, long dstParentId);
    Task DeleteAsync(long groupId, long fileId);
    Task DeleteTreeAsync(long groupId, long fileId, bool isDir, CancellationToken ct = default);
    Task<FileInfoDto?> UploadAsync(long groupId, long parentId, string name, Stream body,
        Hashes hashes, long? overwriteFileId);
    Hashes ComputeHashes(Stream stream);
}

public sealed class WpsClient : IWpsClient
{
    private const string DriveHostBusiness = "https://365.kdocs.cn";
    private const string DriveHostPersonal = "https://drive.kdocs.cn";
    private const string PrefixBusiness = "/3rd/drive";
    private const string LoginCheckUrl = "https://account.kdocs.cn/api/v3/islogin";

    private readonly string _mode;
    private readonly int _timeoutSec;
    private readonly HttpClient _api;
    private readonly HttpClient _store;
    private readonly object _companyLock = new();

    public string Cookie { get; set; }
    public string UserAgent { get; }
    public long CompanyId { get; private set; }

    public WpsClient(string cookie, string userAgent, string mode, long companyId, int timeoutSec)
    {
        Cookie = cookie?.Trim() ?? "";
        UserAgent = string.IsNullOrWhiteSpace(userAgent) ? AppConfig.DefaultUa : userAgent;
        _mode = mode == "personal" ? "personal" : "business";
        CompanyId = companyId;
        _timeoutSec = Math.Max(15, timeoutSec);

        _api = new HttpClient { Timeout = TimeSpan.FromSeconds(_timeoutSec) };
        // 下载专用连接：自定义 socket 调大 TCP 接收窗口。
        // 根因：默认 64KB 接收窗口在高带宽×延迟链路上吞吐 = 窗口/RTT ≈ 64KB/30ms ≈ 2.4MB/s
        //（实测吻合；Python/OpenSSL 栈不受此限能跑 ~15MB/s）。1MB 窗口即可跑满带宽。
        _store = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, // 下载直连 CDN，不走系统代理（避免代理瓶颈）
            ConnectCallback = async (ctx, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 1 << 20 };
                await socket.ConnectAsync(ctx.DnsEndPoint, ct);
                var stream = new NetworkStream(socket, ownsSocket: true);
                if (ctx.InitialRequestMessage.RequestUri?.Scheme != "https") return stream;
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = ctx.DnsEndPoint.Host,
                }, ct);
                return ssl;
            },
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        _store.DefaultRequestHeaders.ExpectContinue = false;
    }

    private string DriveHost => _mode == "personal" ? DriveHostPersonal : DriveHostBusiness;
    private string DriveUrl(string path) =>
        DriveHost + (_mode == "personal" ? "" : PrefixBusiness) + path;

    private void SetApiHeaders(HttpRequestMessage req, bool json = false)
    {
        req.Headers.TryAddWithoutValidation("Cookie", Cookie);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", DriveHost + "/");
        req.Headers.TryAddWithoutValidation("Origin", DriveHost);
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        if (json)
        {
            req.Content!.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        }
    }

    private static async Task<JsonObject?> ReadJsonAsync(HttpResponseMessage resp)
    {
        var text = await resp.Content.ReadAsStringAsync();
        try { return JsonNode.Parse(text) as JsonObject; }
        catch { return null; }
    }

    private static string Redact(string url)
    {
        var i = url.IndexOf('?');
        return i >= 0 ? url[..i] + "?…" : url;
    }

    private async Task<JsonObject> SendJsonAsync(HttpMethod method, string url, JsonObject? body, bool retryDuplicate = false)
    {
        Exception? last = null;
        var attempts = retryDuplicate ? 4 : 3;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(method, url);
                if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                SetApiHeaders(req, body != null);
                using var resp = await _api.SendAsync(req);
                var data = await ReadJsonAsync(resp);
                var result = data?["result"]?.GetValue<string>() ?? "";
                var ok = (int)resp.StatusCode == 200 && (result is "" or "ok");
                if (ok) return data ?? new JsonObject();

                var msg = data?["msg"]?.GetValue<string>() ?? "";
                if (retryDuplicate && (int)resp.StatusCode == 403 && result == "fileTaskDuplicated" && attempt < attempts - 1)
                {
                    await Task.Delay(500);
                    continue;
                }
                if ((int)resp.StatusCode >= 500 || (int)resp.StatusCode == 429)
                {
                    last = new WpsException($"{method} {Redact(url)} -> {(int)resp.StatusCode}", (int)resp.StatusCode);
                    await Task.Delay(500 * (attempt + 1));
                    continue;
                }
                throw new WpsException($"{method} {Redact(url)} -> {(int)resp.StatusCode}: {result} {msg}".Trim(), (int)resp.StatusCode);
            }
            catch (WpsException) { throw; }
            catch (Exception ex) { last = ex; await Task.Delay(500 * (attempt + 1)); }
        }
        throw new WpsException("请求失败：" + (last?.Message ?? "未知错误"));
    }

    private async Task<JsonObject> GetJsonAsync(string url, Dictionary<string, string>? query = null)
    {
        if (query != null && query.Count > 0)
            url += (url.Contains('?') ? "&" : "?") + string.Join("&", query.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));
        return await SendJsonAsync(HttpMethod.Get, url, null);
    }

    public async Task<LoginInfo> CheckLoginAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, LoginCheckUrl);
        SetApiHeaders(req);
        using var resp = await _api.SendAsync(req);
        if ((int)resp.StatusCode != 200)
            throw new WpsException($"islogin -> {(int)resp.StatusCode}（Cookie 可能已过期）", (int)resp.StatusCode);
        var data = await ReadJsonAsync(resp);
        var result = data?["result"]?.GetValue<string>() ?? "";
        if (result is not ("" or "ok"))
            throw new WpsException("islogin: " + (data?["msg"]?.GetValue<string>() ?? result));
        var uid = 0L; var cid = 0L;
        try { uid = data?["userid"]?.GetValue<long>() ?? 0; } catch { }
        try { cid = data?["current_companyid"]?.GetValue<long>() ?? data?["companyid"]?.GetValue<long>() ?? 0; } catch { }
        if (data?["result"] == null) { }
        lock (_companyLock) { if (cid > 0 && CompanyId == 0) CompanyId = cid; }
        return new LoginInfo { UserId = uid, CompanyId = CompanyId };
    }

    private async Task<long> RequireCompanyAsync()
    {
        if (CompanyId > 0) return CompanyId;
        await CheckLoginAsync();
        if (CompanyId > 0) return CompanyId;
        throw new WpsException("无法确定企业 ID（company_id），请在配置里手动填写");
    }

    public async Task<List<WpsGroup>> ListGroupsAsync()
    {
        var out_ = new List<WpsGroup>();
        if (_mode == "personal")
        {
            var data = await GetJsonAsync(DriveUrl("/api/v3/groups"));
            foreach (var g in data["groups"]?.AsArray() ?? [])
            {
                var gid = g?["id"]?.GetValue<long>() ?? 0;
                if (gid > 0) out_.Add(new WpsGroup { GroupId = gid, Name = g?["name"]?.GetValue<string>() ?? $"group-{gid}", Kind = "personal" });
            }
            return out_;
        }
        var company = await RequireCompanyAsync();

        // 企业全部组（v3 groups）：团队群（如 08班、2026电信大家庭）只在这里返回，分页拉全。
        try
        {
            const int limit = 100;
            for (var offset = 0; offset < 5000; offset += limit)
            {
                var data = await GetJsonAsync(DriveUrl($"/api/v3/groups?offset={offset}&limit={limit}"));
                var arr = data["groups"]?.AsArray() ?? [];
                foreach (var g in arr)
                {
                    var gid = g?["id"]?.GetValue<long>() ?? 0;
                    if (gid > 0 && !out_.Any(x => x.GroupId == gid))
                        out_.Add(new WpsGroup { GroupId = gid, Name = g?["name"]?.GetValue<string>() ?? $"group-{gid}", Kind = "team" });
                }
                if (arr.Count == 0 || data["has_next"]?.GetValue<bool>() != true) break;
            }
        }
        catch { } // v3 不可用时退回下面两个接口

        var url = $"{DriveHostBusiness}/3rd/plus/groups/v1/companies/{company}/users/self/groups/private";
        var data2 = await GetJsonAsync(url);
        foreach (var g in data2["groups"]?.AsArray() ?? [])
        {
            var gid = g?["group_id"]?.GetValue<long>() ?? g?["id"]?.GetValue<long>() ?? 0;
            if (gid > 0 && !out_.Any(x => x.GroupId == gid))
                out_.Add(new WpsGroup { GroupId = gid, Name = g?["name"]?.GetValue<string>() ?? $"group-{gid}", Kind = "personal" });
        }

        // 团队/知识库群组（如 2026电信大家庭）：groups/private 往往缺它们。
        // 知识库列表接口返回各团队的 group 信息，通用提取 group_id+name，标记为 team。
        try
        {
            var wiki = await GetJsonAsync(
                $"{DriveHostBusiness}/wiki/api/v1/doclib/list?filter_status=success&page_size=100&roles=admin&roles=normal&roles=owner");
            var acc = new Dictionary<long, string>();
            CollectGroups(wiki, acc);
            foreach (var kv in acc)
                if (kv.Key > 0 && !out_.Any(g => g.GroupId == kv.Key))
                    out_.Add(new WpsGroup { GroupId = kv.Key, Name = kv.Value, Kind = "team" });
        }
        catch { } // 知识库接口不可用时保持现有组列表

        return out_;
    }

    /// <summary>递归提取 JSON 中所有群组（兼容三种形态：group:{id,name}、{group_id,name}、{drive_id,doclib_name}）。</summary>
    private static void CollectGroups(JsonNode? node, Dictionary<long, string> acc)
    {
        if (node is JsonObject o)
        {
            try
            {
                if (o["group"] is JsonObject g)
                {
                    var gid = ToL(g["id"]);
                    var name = g["name"]?.GetValue<string>() ?? "";
                    if (gid > 0 && name.Length > 0) acc[gid] = name;
                }
                var gid2 = ToL(o["group_id"]);
                var name2 = o["name"]?.GetValue<string>() ?? "";
                if (gid2 > 0 && name2.Length > 0 && o["type"]?.GetValue<string>() is not "corpspecial" and not "corptmp")
                    acc.TryAdd(gid2, name2);
                // 知识库 doclib/list 形态：drive_id（文件访问 id）+ doclib_name
                var did = ToL(o["drive_id"]);
                var dname = o["doclib_name"]?.GetValue<string>() ?? "";
                if (did > 0 && dname.Length > 0) acc[did] = dname;
            }
            catch { }
            foreach (var kv in o) CollectGroups(kv.Value, acc);
        }
        else if (node is JsonArray arr)
        {
            foreach (var x in arr) CollectGroups(x, acc);
        }
    }

    public async Task<List<FileInfoDto>> ListDirAsync(long groupId, long parentId)
    {
        var result = new List<FileInfoDto>();
        long offset = 0;
        for (var page = 0; page < 500; page++)
        {
            var url = DriveUrl($"/api/v5/groups/{groupId}/files");
            var data = await GetJsonAsync(url, new Dictionary<string, string>
            {
                ["parentid"] = parentId.ToString(),
                ["offset"] = offset.ToString(),
                ["count"] = "200",
            });
            var files = data["files"]?.AsArray() ?? [];
            foreach (var f in files)
            {
                if (f is not JsonObject o) continue;
                var id = o["id"]?.GetValue<long>() ?? 0;
                if (id == 0) continue;
                result.Add(new FileInfoDto
                {
                    GroupId = o["groupid"]?.GetValue<long>() ?? groupId,
                    ParentId = o["parentid"]?.GetValue<long>() ?? parentId,
                    Id = id,
                    Name = o["fname"]?.GetValue<string>() ?? "",
                    Size = o["fsize"]?.GetValue<long>() ?? 0,
                    Ftype = o["ftype"]?.GetValue<string>() ?? "file",
                    Ctime = o["ctime"]?.GetValue<long>() ?? 0,
                    Mtime = o["mtime"]?.GetValue<long>() ?? 0,
                });
            }
            var next = data["next_offset"]?.GetValue<long>() ?? -1;
            if (next < 0 || files.Count == 0) return result;
            offset = next;
        }
        throw new WpsException("list files: 分页过多");
    }

    // 下载直链缓存（预签名 URL 有效期远长于 15 分钟），浏览过的文件再下载可省一次 API 往返
    private readonly ConcurrentDictionary<long, (string Url, DateTime Exp)> _dlUrlCache = new();

    // 多直链缓存：CDN 按直链（签名）限速，多条独立直链并行可成倍突破（实测四链 ~5.7×单链）
    private readonly ConcurrentDictionary<long, (List<string> Urls, DateTime Exp)> _dlUrlsCache = new();

    public async Task<string> GetDownloadUrlAsync(long groupId, long fileId, bool forceNew = false)
    {
        if (!forceNew && _dlUrlCache.TryGetValue(fileId, out var hit) && DateTime.UtcNow < hit.Exp) return hit.Url;
        var url = DriveUrl($"/api/v5/groups/{groupId}/files/{fileId}/download");
        var data = await GetJsonAsync(url, new Dictionary<string, string> { ["support_checksums"] = "sha1" });
        var u = data["url"]?.GetValue<string>() ?? "";
        if (string.IsNullOrEmpty(u)) throw new WpsException("download: 空 url");
        _dlUrlCache[fileId] = (u, DateTime.UtcNow.AddMinutes(15));
        return u;
    }

    /// <summary>拿 count 条相互独立的直链（每次调用 download API 返回不同签名 URL），15 分钟缓存复用。</summary>
    public async Task<List<string>> GetDownloadUrlsAsync(long groupId, long fileId, int count)
    {
        if (_dlUrlsCache.TryGetValue(fileId, out var hit) && DateTime.UtcNow < hit.Exp && hit.Urls.Count >= count)
            return hit.Urls.Take(count).ToList();
        var urls = new List<string>();
        for (var i = 0; i < count; i++)
        {
            try { urls.Add(await GetDownloadUrlAsync(groupId, fileId, forceNew: true)); }
            catch (Exception) when (i > 0) { break; } // 拿不到足够多链时用已有的
        }
        if (urls.Count > 0)
            _dlUrlsCache[fileId] = (urls, DateTime.UtcNow.AddMinutes(15));
        return urls;
    }

    public async Task<Stream> OpenDownloadAsync(long groupId, long fileId, long? offset = null, string? url = null)
    {
        url ??= await GetDownloadUrlAsync(groupId, fileId);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", DriveHost + "/");
        req.Headers.TryAddWithoutValidation("Cookie", Cookie);
        // 总是带 Range（含 offset=0）：响应为 206 部分内容，读满后连接可复用——
        // 全量流（200）中途放弃会作废连接，每块都要重新握手+TCP 慢启动，速度锯齿状。
        req.Headers.Range = new RangeHeaderValue(offset ?? 0, null);
        // 连接建立加 30s 超时：_store 整体是 InfiniteTimeSpan（大文件流式下载不能整体限时），
        // 但 CDN 停滞时 SendAsync 会永久挂起（曾致 1.4GB 团队文件复制卡死在 0%）。
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var resp = await _store.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if ((int)resp.StatusCode >= 400)
        {
            var body = await resp.Content.ReadAsStringAsync();
            throw new WpsException($"download -> {(int)resp.StatusCode}: {Truncate(body, 160)}", (int)resp.StatusCode);
        }
        var stream = await resp.Content.ReadAsStreamAsync();
        return new StreamWithDispose(stream, resp);
    }

    // ---------------- 企业配额（真实容量） ---------------- //
    private long _quotaTotal = -1, _quotaUsed = -1;
    private DateTime _quotaTs = DateTime.MinValue;

    /// <summary>当前配额快照（未就绪时返回 -1）。</summary>
    public (long Total, long Used) GetQuotaSnapshot() => (_quotaTotal, _quotaUsed);

    /// <summary>刷新企业配额（business: service-space；personal: /api/v3/spaces）。10 分钟缓存。</summary>
    public async Task RefreshQuotaAsync()
    {
        if (DateTime.UtcNow - _quotaTs < TimeSpan.FromMinutes(10)) return;
        if (_mode == "personal")
        {
            try
            {
                var d = await GetJsonAsync(DriveUrl("/api/v3/spaces"));
                var t = ToL(d["total"]); var u = ToL(d["used"]);
                if (t > 0) { _quotaTotal = t; _quotaUsed = u; _quotaTs = DateTime.UtcNow; }
            }
            catch { }
            return;
        }
        var company = await RequireCompanyAsync();
        var data = await GetJsonAsync(
            $"{DriveHostBusiness}/3rd/plussvr/compose/v1/u/companies/batch/service-space?comp_ids={company}");
        foreach (var it in data["info"]?.AsArray() ?? [])
        {
            if (ToL(it?["id"]) == company)
            {
                var total = ToL(it?["space_total"]);
                var used = ToL(it?["space_used"]);
                if (total > 0) { _quotaTotal = total; _quotaUsed = used; _quotaTs = DateTime.UtcNow; }
                break;
            }
        }
    }

    /// <summary>团队文档（知识库）接口探测：多方法 × 多候选路径，输出原始响应供诊断。</summary>
    public async Task<List<string>> ProbeTeamSpacesAsync()
    {
        var company = await RequireCompanyAsync();
        var result = new List<string>();
        var candidates = new (string Method, string Url)[]
        {
            ("GET",  $"{DriveHostBusiness}/wiki/api/v1/doclib/list?filter_status=success&page_size=100&roles=admin&roles=normal&roles=owner"),
            ("GET",  $"{DriveHostBusiness}/3rd/plus/groups/v1/companies/{company}/users/self/groups/private"),
            ("POST", $"{DriveHostBusiness}/3rd/drive/api/v3/company/{company}/spaces"),
        };
        foreach (var (method, url) in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(new HttpMethod(method), url);
                SetApiHeaders(req);
                if (method == "POST") req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var resp = await _api.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                result.Add($"{method} {url.Substring(DriveHostBusiness.Length)} -> {(int)resp.StatusCode}\n      " +
                           Truncate(body, 600));
            }
            catch (Exception ex)
            {
                result.Add("❌ " + method + " " + url.Substring(DriveHostBusiness.Length) + " -> " + Truncate(ex.Message, 140));
            }
        }

        // 知识库（wiki）体系：用户抓包确认的端点，盲测常见分页请求体
        var wikiUrl = $"{DriveHostBusiness}/wiki/api/v1/doclibs";
        var wikiBodies = new[]
        {
            "{\"page\":1,\"size\":100}",
            "{\"curPage\":1,\"pageSize\":100}",
            "{\"pageNo\":1,\"pageSize\":100}",
            "{\"page\":1,\"limit\":100}",
            "{}",
        };
        foreach (var bodyJson in wikiBodies)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, wikiUrl);
                SetApiHeaders(req);
                req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
                using var resp = await _api.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                result.Add($"POST /wiki/api/v1/doclibs  body={bodyJson} -> {(int)resp.StatusCode}\n      " +
                           Truncate(body, 700));
            }
            catch (Exception ex)
            {
                result.Add("❌ POST /wiki/api/v1/doclibs body=" + bodyJson + " -> " + Truncate(ex.Message, 140));
            }
        }
        return result;
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    private static long ToL(JsonNode? n, long def = 0)
    {
        if (n == null) return def;
        try
        {
            if (n is JsonValue v && v.TryGetValue<long>(out var l)) return l;
            if (n is JsonValue s && s.TryGetValue<string>(out var str) && long.TryParse(str, out var l2)) return l2;
        }
        catch { }
        return def;
    }

    public async Task<long> MkdirAsync(long groupId, long parentId, string name)
    {
        var body = new JsonObject { ["groupid"] = groupId, ["parentid"] = parentId, ["name"] = name };
        var data = await SendJsonAsync(HttpMethod.Post, DriveUrl("/api/v5/files/folder"), body, retryDuplicate: true);
        var id = ToL(data["id"]);
        if (id == 0) throw new WpsException("mkdir: 响应缺少 id");
        return id;
    }

    public Task RenameAsync(long groupId, long fileId, string newName)
        => SendJsonAsync(HttpMethod.Put, DriveUrl($"/api/v3/groups/{groupId}/files/{fileId}"),
            new JsonObject { ["fname"] = newName }, retryDuplicate: true)
            .ContinueWith(_ => Task.CompletedTask).Unwrap();

    public Task MoveAsync(long srcGroupId, long fileId, long dstGroupId, long dstParentId)
        => SendJsonAsync(HttpMethod.Post,
            DriveUrl($"/api/v3/groups/{srcGroupId}/files/batch/move"),
            new JsonObject
            {
                ["fileids"] = new JsonArray(fileId),
                ["target_groupid"] = dstGroupId,
                ["target_parentid"] = dstParentId,
            }, retryDuplicate: true).ContinueWith(_ => Task.CompletedTask).Unwrap();

    public Task CopyAsync(long srcGroupId, long fileId, long dstGroupId, long dstParentId)
        => SendJsonAsync(HttpMethod.Post,
            DriveUrl($"/api/v3/groups/{srcGroupId}/files/batch/copy"),
            new JsonObject
            {
                ["fileids"] = new JsonArray(fileId),
                ["groupid"] = srcGroupId,
                ["target_groupid"] = dstGroupId,
                ["target_parentid"] = dstParentId,
                ["duplicated_name_model"] = 1,
            }, retryDuplicate: true).ContinueWith(_ => Task.CompletedTask).Unwrap();

    public async Task DeleteAsync(long groupId, long fileId)
    {
        try
        {
            await SendJsonAsync(HttpMethod.Post,
                DriveUrl($"/api/v3/groups/{groupId}/files/batch/delete"),
                new JsonObject { ["fileids"] = new JsonArray(fileId) }, retryDuplicate: true);
        }
        catch (WpsException ex) when (ex.Status == 404)
        {
            // 目标已不存在：视为删除成功（幂等）。
            // 注意：这里曾把一切异常都吞掉（ContinueWith 丢弃结果），删除失败完全无感知，
            // 配合云端列表最终一致延迟会形成"删除→失效→重列→复活→再删"死循环。
        }
    }

    /// <summary>递归删除：目录先删全部子项再删自身（云端接口对非空目录可能失败）。
    /// ct 用于超时中断（WinFsp/WebDAV 层都有硬超时，防止大目录删除无限阻塞）。</summary>
    public async Task DeleteTreeAsync(long groupId, long fileId, bool isDir, CancellationToken ct = default)
    {
        if (!isDir)
        {
            ct.ThrowIfCancellationRequested();
            await DeleteAsync(groupId, fileId);
            return;
        }
        try
        {
            var children = await ListDirAsync(groupId, fileId);
            foreach (var c in children)
            {
                ct.ThrowIfCancellationRequested();
                await DeleteTreeAsync(c.GroupId > 0 ? c.GroupId : groupId, c.Id, c.IsDir, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 子项枚举失败不再静默吞掉：记录后仍尝试删目录本身
            Console.Error.WriteLine($"[DeleteTree] 列子项失败 gid={groupId} fid={fileId}: {ex.Message}");
        }
        ct.ThrowIfCancellationRequested();
        await DeleteAsync(groupId, fileId);
    }

    public Hashes ComputeHashes(Stream stream)
    {
        using var h1 = SHA1.Create();
        using var h256 = SHA256.Create();
        using var h5 = MD5.Create();
        long size = 0;
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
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

    /// <summary>
    /// 把上传 plan 的 request.headers 应用到请求上。
    /// Content-* 属于内容头，必须放到 Content.Headers（放请求头会抛 Misused header name）。
    /// </summary>
    internal static void ApplyPlanHeaders(HttpRequestMessage req, JsonObject? headers, Stream body)
    {
        if (headers == null) return;
        foreach (var kv in headers)
        {
            var name = kv.Key;
            var value = kv.Value?.GetValue<string>() ?? "";
            if (name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
            {
                req.Content ??= new StreamContent(body);
                if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue(value);
                else
                    req.Content.Headers.TryAddWithoutValidation(name, value);
            }
            else
            {
                req.Headers.TryAddWithoutValidation(name, value);
            }
        }
    }

    public async Task<FileInfoDto?> UploadAsync(long groupId, long parentId, string name,
        Stream body, Hashes hashes, long? overwriteFileId)
    {
        // 1) create_update
        var cu = new JsonObject
        {
            ["group_id"] = groupId.ToString(),
            ["name"] = name,
            ["parent_id"] = parentId.ToString(),
            ["sha1"] = hashes.Sha1,
            ["sha256"] = hashes.Sha256,
            ["md5"] = hashes.Md5,
            ["size"] = hashes.Size.ToString(),
            ["client_stores"] = "ks3",
            ["with_rapid"] = true,
        };
        if (overwriteFileId is > 0) cu["file_id"] = overwriteFileId.Value.ToString();
        var plan = await SendJsonAsync(HttpMethod.Put, DriveUrl("/api/v5/files/upload/create_update"), cu);
        var storeUrl = plan["url"]?.GetValue<string>() ?? "";
        if (string.IsNullOrEmpty(storeUrl)) throw new WpsException("create_update: 响应没有上传地址");

        // 2) store put
        body.Seek(0, SeekOrigin.Begin);
        var method = plan["method"]?.GetValue<string>() ?? "PUT";
        string etag, key, sha1;
        if (overwriteFileId is > 0) _dlUrlCache.TryRemove(overwriteFileId.Value, out _); // 内容已变，作废旧直链

        using (var storeReq = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), storeUrl))
        {
            ApplyPlanHeaders(storeReq, plan["request"]?["headers"]?.AsObject(), body);

            var formData = plan["request"]?["formData"]?.AsObject();
            if (formData is { Count: > 0 })
            {
                var mp = new MultipartFormDataContent();
                foreach (var kv in formData) mp.Add(new StringContent(kv.Value?.GetValue<string>() ?? ""), kv.Key);
                var fc = new StreamContent(body);
                fc.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                mp.Add(fc, "file", "blob");
                storeReq.Content = mp;
            }
            else
            {
                var prevType = storeReq.Content?.Headers.ContentType?.ToString();
                var sc = new StreamContent(new BufferedStream(body, 1 << 20));
                sc.Headers.ContentLength = hashes.Size;
                if (prevType != null) sc.Headers.ContentType = new MediaTypeHeaderValue(prevType);
                storeReq.Content = sc;
            }

            using var storeResp = await _store.SendAsync(storeReq);
            var storeBody = await storeResp.Content.ReadAsStringAsync();
            var expect = plan["response"]?["expect_code"]?.AsArray() ?? [];
            var ok = (int)storeResp.StatusCode is >= 200 and < 300 ||
                     expect.Any(e => e?.GetValue<int>() == (int)storeResp.StatusCode);
            if (!ok)
                throw new WpsException($"store put -> {(int)storeResp.StatusCode}: {Truncate(storeBody, 160)}", (int)storeResp.StatusCode);

            JsonObject? parsed = null;
            try { parsed = JsonNode.Parse(storeBody) as JsonObject; } catch { }

            var rcfg = plan["response"];
            static string RespArg(JsonNode? spec, HttpResponseHeaders h, JsonObject? bodyJson)
            {
                var s = spec?.GetValue<string>() ?? "";
                if (string.IsNullOrEmpty(s)) return "";
                if (s.StartsWith("header."))
                    return h.TryGetValues(s["header.".Length..], out var vals) ? vals.FirstOrDefault() ?? "" : "";
                if (s.StartsWith("body.") && bodyJson != null)
                    return bodyJson[s["body.".Length..]]?.GetValue<string>() ?? "";
                return "";
            }

            etag = RespArg(rcfg?["args_etag"], storeResp.Headers, parsed);
            if (string.IsNullOrEmpty(etag))
            {
                etag = storeResp.Headers.ETag?.Tag?.Trim('"') ?? "";
                if (etag.StartsWith("W/")) etag = etag[2..].Trim('"');
                if (string.IsNullOrEmpty(etag)) etag = parsed?["md5"]?.GetValue<string>() ?? "";
            }
            key = RespArg(rcfg?["args_key"], storeResp.Headers, parsed);
            if (string.IsNullOrEmpty(key)) key = parsed?["newfilename"]?.GetValue<string>() ?? "";
            if (string.IsNullOrEmpty(key) && (parsed?["sha1"]?.GetValue<string>()?.Length ?? 0) == 40)
                key = parsed!["sha1"]!.GetValue<string>();
            if (string.IsNullOrEmpty(key))
                key = storeResp.Headers.Contains("x-obs-save-key") ? string.Join(",", storeResp.Headers.GetValues("x-obs-save-key")) : "";
            sha1 = parsed?["sha1"]?.GetValue<string>() ?? (key.Length == 40 ? key : hashes.Sha1);
            if (string.IsNullOrEmpty(key)) throw new WpsException("store put: 无法确定对象 key");
        }

        // 3) commit
        var commit = new JsonObject
        {
            ["etag"] = etag,
            ["groupid"] = groupId,
            ["key"] = key,
            ["name"] = name,
            ["parentid"] = parentId,
            ["sha1"] = sha1,
            ["size"] = hashes.Size,
            ["store"] = plan["store"]?.GetValue<string>() ?? "",
            ["storekey"] = key,
        };
        if (overwriteFileId is > 0)
        {
            commit["file_id"] = overwriteFileId.Value;
            commit["isUpNewVer"] = true;
        }
        var data = await SendJsonAsync(HttpMethod.Post, DriveUrl("/api/v5/files/file"), commit);
        var newId = ToL(data["id"]);
        if (newId == 0) return null;
        return new FileInfoDto { GroupId = groupId, ParentId = parentId, Id = newId, Name = name, Size = hashes.Size, Ftype = "file" };
    }

    private sealed class StreamWithDispose(Stream inner, HttpResponseMessage owner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing) { if (disposing) { inner.Dispose(); owner.Dispose(); } }
    }
}

/// <summary>内存假实现：用于 selftest 验证 WebDAV 协议层（不访问网络）。</summary>
public sealed class FakeWpsClient : IWpsClient
{
    private long _nextId = 1000;
    private readonly Dictionary<(long gid, long pid), List<FileInfoDto>> _dirs = new();
    private readonly Dictionary<long, byte[]> _content = new();
    private readonly List<WpsGroup> _groups =
    [
        new WpsGroup { GroupId = 1, Name = "我的云文档" },
        new WpsGroup { GroupId = 2, Name = "团队文档" },
    ];

    public FakeWpsClient()
    {
        _dirs[(1, 0)] =
        [
            new FileInfoDto { GroupId = 1, ParentId = 0, Id = 10, Name = "sub", Size = 0, Ftype = "folder" },
            new FileInfoDto { GroupId = 1, ParentId = 0, Id = 11, Name = "hello.txt", Size = 5, Ftype = "file" },
        ];
        _dirs[(1, 10)] = [new FileInfoDto { GroupId = 1, ParentId = 10, Id = 20, Name = "b.txt", Size = 7, Ftype = "file" }];
        _dirs[(2, 0)] = [];
        _content[11] = "hello"u8.ToArray();
        _content[20] = "world!!"u8.ToArray();
    }

    public Task<LoginInfo> CheckLoginAsync() => Task.FromResult(new LoginInfo { UserId = 1, CompanyId = 1 });
    public Task<List<WpsGroup>> ListGroupsAsync() => Task.FromResult(new List<WpsGroup>(_groups));

    /// <summary>模拟云端列表最终一致：这些条目删除后仍会被 ListDirAsync 返回（selftest 墓碑回归用）。</summary>
    public readonly List<FileInfoDto> Ghosts = new();

    public Task<List<FileInfoDto>> ListDirAsync(long groupId, long parentId)
    {
        var list = new List<FileInfoDto>(_dirs.TryGetValue((groupId, parentId), out var l) ? l : []);
        list.AddRange(Ghosts.Where(g => g.GroupId == groupId && g.ParentId == parentId));
        return Task.FromResult(list);
    }

    public Task<string> GetDownloadUrlAsync(long groupId, long fileId, bool forceNew = false) => Task.FromResult("fake://download/" + fileId);

    public Task<List<string>> GetDownloadUrlsAsync(long groupId, long fileId, int count)
        => Task.FromResult(Enumerable.Repeat("fake://download/" + fileId, count).ToList());

    public Task<Stream> OpenDownloadAsync(long groupId, long fileId, long? offset = null, string? url = null)
        => Task.FromResult<Stream>(new MemoryStream(_content.TryGetValue(fileId, out var b) ? b : []));

    public Task<List<string>> ProbeTeamSpacesAsync() => Task.FromResult(new List<string>
        { "✅ OK  (fake) groups/private", "❌ (fake) 其他接口 -> 跳过" });

    public Task RefreshQuotaAsync() => Task.CompletedTask;
    public (long Total, long Used) GetQuotaSnapshot() => (-1, -1);
    public Task DeleteTreeAsync(long groupId, long fileId, bool isDir, CancellationToken ct = default) => DeleteAsync(groupId, fileId);

    public Task<long> MkdirAsync(long groupId, long parentId, string name)
    {
        var id = ++_nextId;
        _dirs.TryAdd((groupId, parentId), []);
        _dirs[(groupId, parentId)].Add(new FileInfoDto { GroupId = groupId, ParentId = parentId, Id = id, Name = name, Size = 0, Ftype = "folder" });
        _dirs[(groupId, id)] = [];
        return Task.FromResult(id);
    }

    private FileInfoDto? Find(long gid, long fileId)
    {
        foreach (var kv in _dirs)
            foreach (var e in kv.Value)
                if (e.Id == fileId) return e;
        return null;
    }

    public Task RenameAsync(long groupId, long fileId, string newName)
    {
        var e = Find(groupId, fileId); if (e != null) e.Name = newName;
        return Task.CompletedTask;
    }

    public Task MoveAsync(long srcGroupId, long fileId, long dstGroupId, long dstParentId)
    {
        var e = Find(srcGroupId, fileId); if (e == null) return Task.CompletedTask;
        foreach (var kv in _dirs) kv.Value.Remove(e);
        _dirs.TryAdd((dstGroupId, dstParentId), []);
        e.GroupId = dstGroupId; e.ParentId = dstParentId;
        _dirs[(dstGroupId, dstParentId)].Add(e);
        return Task.CompletedTask;
    }

    public Task CopyAsync(long srcGroupId, long fileId, long dstGroupId, long dstParentId)
    {
        var e = Find(srcGroupId, fileId); if (e == null) return Task.CompletedTask;
        var copy = new FileInfoDto { GroupId = dstGroupId, ParentId = dstParentId, Id = ++_nextId, Name = e.Name, Size = e.Size, Ftype = e.Ftype };
        _dirs.TryAdd((dstGroupId, dstParentId), []);
        _dirs[(dstGroupId, dstParentId)].Add(copy);
        if (!e.IsDir && _content.TryGetValue(e.Id, out var bytes)) _content[copy.Id] = bytes;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(long groupId, long fileId)
    {
        foreach (var kv in _dirs) kv.Value.RemoveAll(e => e.Id == fileId);
        return Task.CompletedTask;
    }

    public async Task<FileInfoDto?> UploadAsync(long groupId, long parentId, string name, Stream body, Hashes hashes, long? overwriteFileId)
    {
        body.Seek(0, SeekOrigin.Begin);
        using var ms = new MemoryStream();
        await body.CopyToAsync(ms);
        var bytes = ms.ToArray();
        var id = overwriteFileId is > 0 ? overwriteFileId.Value : ++_nextId;
        _content[id] = bytes;
        var entries = _dirs.TryGetValue((groupId, parentId), out var l) ? l : (_dirs[(groupId, parentId)] = []);
        entries.RemoveAll(e => e.Name == name);
        var dto = new FileInfoDto { GroupId = groupId, ParentId = parentId, Id = id, Name = name, Size = bytes.Length, Ftype = "file" };
        entries.Add(dto);
        return dto;
    }

    public Hashes ComputeHashes(Stream stream) => new WpsClient("", null, "business", 0, 30).ComputeHashes(stream);
}
