using System.Diagnostics;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace WpsMount;

public sealed class LoginResult
{
    public bool Ok;
    public string Message = "";
    public string Cookie = "";
    public string UserAgent = "";
    public long CompanyId;
}

/// <summary>通过浏览器调试协议(CDP)自动登录 WPS 并抓取 Cookie / User-Agent。</summary>
public static class LoginWizard
{
    private static readonly string[] CookieHints = ["wps_sid", "kso_sid", "wps_sid_2", "kso_sid_2"];

    private static readonly string[] BrowserCandidates =
    [
        "%ProgramFiles(x86)%\\Microsoft\\Edge\\Application\\msedge.exe",
        "%ProgramFiles%\\Microsoft\\Edge\\Application\\msedge.exe",
        "%LocalAppData%\\Microsoft\\Edge\\Application\\msedge.exe",
        "%ProgramFiles%\\Google\\Chrome\\Application\\chrome.exe",
        "%ProgramFiles(x86)%\\Google\\Chrome\\Application\\chrome.exe",
        "%LocalAppData%\\Google\\Chrome\\Application\\chrome.exe",
    ];

    /// <summary>注册表 App Paths 兜底（覆盖绿色版/自定义路径安装的 Edge/Chrome）。</summary>
    private static string? FindBrowserInRegistry()
    {
        var keys = new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe",
        };
        foreach (var root in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            foreach (var k in keys)
                try
                {
                    using var key = root.OpenSubKey(k);
                    var v = key?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        var path = Environment.ExpandEnvironmentVariables(v.Trim('"'));
                        if (File.Exists(path)) return path;
                    }
                }
                catch { }
        return null;
    }

    public static string? FindBrowser(string? explicitPath = null)
    {
        if (!string.IsNullOrEmpty(explicitPath) && File.Exists(explicitPath)) return explicitPath;
        foreach (var pattern in BrowserCandidates)
        {
            var p = Environment.ExpandEnvironmentVariables(pattern);
            if (File.Exists(p)) return p;
        }
        return FindBrowserInRegistry();
    }

    public static string LoginUrl(string mode) => mode == "personal" ? "https://www.kdocs.cn/" : "https://365.kdocs.cn/";

    private static int FreePort()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<JsonObject?> GetJsonAsync(string url, int timeoutSec = 2)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSec) };
        var text = await http.GetStringAsync(url);
        return JsonNode.Parse(text) as JsonObject;
    }

    // ---------------- 极简 CDP 会话 ---------------- //
    private sealed class CdpSession : IDisposable
    {
        private readonly ClientWebSocket _ws = new();
        private long _id;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();

        /// <summary>CDP 事件回调（Network.requestWillBeSent 等），由后台接收泵分发。</summary>
        public Action<JsonObject>? OnEvent;

        public static async Task<CdpSession> ConnectAsync(string wsUrl, int timeoutSec = 15)
        {
            var s = new CdpSession();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
            await s._ws.ConnectAsync(new Uri(wsUrl), cts.Token);
            s.StartPump();
            return s;
        }

        // 后台接收泵：持续读消息——响应按 id 唤醒等待者，事件交给 OnEvent
        private void StartPump()
        {
            _ = Task.Run(async () =>
            {
                var buf = new byte[4 * 1024 * 1024];
                try
                {
                    while (_ws.State == WebSocketState.Open)
                    {
                        using var ms = new MemoryStream();
                        WebSocketReceiveResult r;
                        do
                        {
                            r = await _ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                            await ms.WriteAsync(buf, 0, r.Count);
                        } while (!r.EndOfMessage);
                        var json = JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray())) as JsonObject;
                        if (json == null) continue;
                        var id = json["id"]?.GetValue<long>();
                        if (id.HasValue && _pending.TryRemove(id.Value, out var tcs))
                        {
                            if (json["error"] != null)
                                tcs.TrySetException(new WpsException("CDP 失败: " + json["error"].ToString()));
                            else
                                tcs.TrySetResult(json["result"] as JsonObject ?? new JsonObject());
                        }
                        else if (!id.HasValue)
                            OnEvent?.Invoke(json);
                    }
                }
                catch { }
            });
        }

        public async Task<JsonObject> CallAsync(string method, JsonObject? parameters = null, int timeoutSec = 15)
        {
            _id++;
            var id = _id;
            var msg = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
            var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
            var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
            cts.Token.Register(() => tcs.TrySetException(new WpsException($"CDP {method} 超时")));
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            return await tcs.Task;
        }

        public void Dispose() => _ws.Dispose();
    }

    private static async Task<CdpSession> OpenBrowserAsync(string exe, string url, int port, string profile, bool headless, Action<string>? log)
    {
        var args =
            $"--remote-debugging-port={port} --user-data-dir=\"{profile}\" --remote-allow-origins=* " +
            "--no-first-run --no-default-browser-check " + (headless ? "--headless=new --disable-gpu " : "") + $"\"{url}\"";
        var proc = Process.Start(new ProcessStartInfo(exe) { Arguments = args, UseShellExecute = false })
            ?? throw new WpsException("浏览器启动失败");
        _browserProcess = proc;
        log?.Invoke("浏览器已启动：" + exe);

        var deadline = DateTime.UtcNow.AddSeconds(45);
        string wsUrl = "";
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var info = await GetJsonAsync($"http://127.0.0.1:{port}/json/version");
                wsUrl = info?["webSocketDebuggerUrl"]?.GetValue<string>() ?? "";
                _versionUa = info?["User-Agent"]?.GetValue<string>() ?? "";
                if (wsUrl.Length > 0) break;
            }
            catch { }
            await Task.Delay(400);
        }
        if (wsUrl.Length == 0) throw new WpsException("浏览器调试端口未就绪（45s 超时）");
        log?.Invoke("已连接浏览器调试端口");
        var session = await CdpSession.ConnectAsync(wsUrl);
        return session;
    }

    private static Process? _browserProcess;
    private static string _versionUa = "";

    private static async Task<JsonArray> GetCookiesAsync(CdpSession browser, int port, Action<string>? log)
    {
        try
        {
            var r = await browser.CallAsync("Storage.getCookies");
            if (r["cookies"] is JsonArray arr && arr.Count > 0) return arr;
            log?.Invoke("浏览器级 Storage.getCookies 返回空，回退页级 Network.getAllCookies");
        }
        catch (Exception ex)
        {
            log?.Invoke("Storage.getCookies 失败，回退页级 Network.getAllCookies：" + ex.Message);
        }
        // 回退：页级（/json 返回的是数组）
        var listText = await new HttpClient { Timeout = TimeSpan.FromSeconds(2) }
            .GetStringAsync($"http://127.0.0.1:{port}/json");
        var targets = JsonNode.Parse(listText) as JsonArray;
        var ws = targets?.FirstOrDefault(t => t?["type"]?.GetValue<string>() == "page")?["webSocketDebuggerUrl"]?.GetValue<string>();
        if (string.IsNullOrEmpty(ws)) throw new WpsException("找不到可读取 Cookie 的页面");
        using var page = await CdpSession.ConnectAsync(ws);
        try { await page.CallAsync("Network.enable"); } catch { }
        var r2 = await page.CallAsync("Network.getAllCookies");
        return r2["cookies"] as JsonArray ?? new JsonArray();
    }

    private static bool LooksLoggedIn(JsonArray cookies, out string namesSample)
    {
        var names = new List<string>();
        var found = false;
        foreach (var c in cookies)
        {
            var n = c?["name"]?.GetValue<string>() ?? "";
            if (n.Length == 0) continue;
            names.Add(n);
            if (CookieHints.Contains(n)) found = true;
            else if (n.IndexOf("sid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     n.IndexOf("login", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     n.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     n.IndexOf("session", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var domain = c?["domain"]?.GetValue<string>() ?? "";
                if (domain.Contains("kdocs.cn") || domain.Contains("wps.cn")) found = true;
            }
        }
        namesSample = string.Join(",", names.Take(12));
        return found;
    }

    private static string BuildCookieHeader(JsonArray cookies)
    {
        var sb = new StringBuilder();
        var seen = new HashSet<string>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var c in cookies)
        {
            var domain = c?["domain"]?.GetValue<string>() ?? "";
            if (!domain.Contains("kdocs.cn") && !domain.Contains("wps.cn")) continue;
            var name = c?["name"]?.GetValue<string>() ?? "";
            var value = c?["value"]?.GetValue<string>() ?? "";
            if (name.Length == 0 || !seen.Add(name)) continue;
            long expires = 0;
            try { expires = c?["expires"]?.GetValue<long>() ?? 0; } catch { }
            if (expires > 0 && expires < now) continue;
            if (sb.Length > 0) sb.Append("; ");
            sb.Append(name).Append('=').Append(value);
        }
        return sb.ToString();
    }

    public static async Task<LoginResult> RunAsync(string mode, int timeoutSec = 600, Action<string>? log = null)
    {
        var exe = FindBrowser();
        if (exe == null) return new LoginResult { Ok = false, Message = "未找到 Edge 或 Chrome，无法自动登录" };
        mode = mode == "personal" ? "personal" : "business";
        var url = LoginUrl(mode);
        var port = FreePort();
        var profile = Path.Combine(Path.GetTempPath(), "wpsmount-login-" + Guid.NewGuid().ToString("N"));
        CdpSession? cdp = null;
        try
        {
            cdp = await OpenBrowserAsync(exe, url, port, profile, headless: false, log);
            log?.Invoke("请在弹出的浏览器里完成登录……");
            var start = DateTime.UtcNow;
            string ua = _versionUa;
            var notifiedNames = false;
            while (DateTime.UtcNow - start < TimeSpan.FromSeconds(timeoutSec))
            {
                var cookies = await GetCookiesAsync(cdp, port, log);

                // 严格判定：必须出现 wps_sid / kso_sid（避免把 wpsqing_autoLoginV1 等未登录追踪 cookie 误判为登录）
                var hasSid = cookies.Any(c =>
                {
                    var n = c?["name"]?.GetValue<string>() ?? "";
                    var v = c?["value"]?.GetValue<string>() ?? "";
                    return (n == "wps_sid" || n == "kso_sid") && v.Length > 0;
                });
                if (!hasSid)
                {
                    if (!notifiedNames)
                    {
                        LooksLoggedIn(cookies, out var namesSample);
                        log?.Invoke($"当前浏览器 cookie：{namesSample}");
                        log?.Invoke("尚未检测到 WPS 登录态——请在浏览器里完成登录（登录成功后会自动继续）");
                        notifiedNames = true;
                    }
                    await Task.Delay(2000);
                    continue;
                }

                var cookie = BuildCookieHeader(cookies);
                if (cookie.Length == 0) { await Task.Delay(2000); continue; }
                log?.Invoke($"已获取 Cookie（长度 {cookie.Length}），正在校验…");

                long companyId = 0;
                try
                {
                    var wc = new WpsClient(cookie, ua, mode, 0, 30);
                    await wc.CheckLoginAsync();
                    companyId = wc.CompanyId;
                    log?.Invoke($"✅ 登录校验通过（企业ID={companyId}）");
                    return new LoginResult { Ok = true, Cookie = cookie, UserAgent = ua, CompanyId = companyId, Message = "登录成功" };
                }
                catch (Exception vex)
                {
                    // islogin 403 = 还没真正登录成功，继续等待而不是误报
                    log?.Invoke("Cookie 校验未通过（可能尚未完成登录）：" + vex.Message + "，继续等待…");
                    await Task.Delay(2000);
                }
            }
            throw new WpsException("等待登录超时——请在浏览器里完成登录后重试");
        }
        catch (Exception ex)
        {
            return new LoginResult { Ok = false, Message = ex.Message };
        }
        finally
        {
            cdp?.Dispose();
            CleanupBrowser();
            try { Directory.Delete(profile, true); } catch { }
        }
    }

    private static void CleanupBrowser()
    {
        try { if (_browserProcess is { HasExited: false }) _browserProcess.Kill(entireProcessTree: true); } catch { }
        _browserProcess = null;
    }

    /// <summary>无头自检：本地起一个页面种下 wps_sid cookie，再用 CDP 读回验证（不访问外网）。</summary>
    public static async Task<LoginResult> SelfTestCdpAsync()
    {
        var dbg = new StringBuilder();
        var exe = FindBrowser();
        if (exe == null) return new LoginResult { Ok = false, Message = "未找到 Edge/Chrome" };

        var httpPort = FreePort();
        var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{httpPort}/");
        listener.Start();
        var gotReq = false;
        _ = Task.Run(async () =>
        {
            try
            {
                var ctx = await listener.GetContextAsync();
                gotReq = true;
                var resp = ctx.Response;
                resp.Cookies.Add(new System.Net.Cookie("wps_sid", "test123", "/"));
                var bytes = Encoding.UTF8.GetBytes("<html><body>fake login ok</body></html>");
                resp.ContentLength64 = bytes.Length;
                await resp.OutputStream.WriteAsync(bytes);
                resp.Close();
            }
            catch (Exception ex) { dbg.AppendLine("http err: " + ex.Message); }
        });

        var port = FreePort();
        var profile = Path.Combine(Path.GetTempPath(), "wpsmount-cdptest-" + Guid.NewGuid().ToString("N"));
        CdpSession? cdp = null;
        try
        {
            cdp = await OpenBrowserAsync(exe, $"http://127.0.0.1:{httpPort}/", port, profile, headless: true, null);
            dbg.AppendLine("devtools ok, UA=" + _versionUa);
            await Task.Delay(2500);
            dbg.AppendLine("本地HTTP收到请求: " + gotReq);

            var r1 = await cdp.CallAsync("Storage.getCookies");
            dbg.AppendLine("Storage.getCookies 响应: " + Trunc(r1.ToJsonString(), 300));

            var listText = await new HttpClient { Timeout = TimeSpan.FromSeconds(2) }
                .GetStringAsync($"http://127.0.0.1:{port}/json");
            dbg.AppendLine("targets: " + Trunc(listText, 500));
            var arr = JsonNode.Parse(listText) as JsonArray;
            var ws = arr?.FirstOrDefault(t => t?["type"]?.GetValue<string>() == "page")?["webSocketDebuggerUrl"]?.GetValue<string>();
            dbg.AppendLine("pageWs=" + ws);
            if (!string.IsNullOrEmpty(ws))
            {
                using var page = await CdpSession.ConnectAsync(ws);
                try { await page.CallAsync("Network.enable"); } catch { }
                var r2 = await page.CallAsync("Network.getAllCookies");
                dbg.AppendLine("页级 Network.getAllCookies 响应: " + Trunc(r2.ToJsonString(), 400));
                var cookies = r2["cookies"] as JsonArray ?? new JsonArray();
                var ok = LooksLoggedIn(cookies, out var namesSample);
                dbg.AppendLine($"cookie 数={cookies.Count}；检测到登录态={ok}；cookie 名={namesSample}");
                return new LoginResult { Ok = ok, UserAgent = _versionUa, Cookie = BuildCookieHeader(cookies), Message = dbg.ToString() };
            }
            return new LoginResult { Ok = false, Message = dbg.ToString() };
        }
        catch (Exception ex)
        {
            return new LoginResult { Ok = false, Message = dbg + "\nCDP 自检异常：" + ex.Message };
        }
        finally
        {
            cdp?.Dispose();
            CleanupBrowser();
            try { Directory.Delete(profile, true); } catch { }
            try { listener.Stop(); } catch { }
        }
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    /// <summary>
    /// 知识库接口抓包：打开 WPS 云文档页（注入已保存的登录 Cookie），
    /// 监听页面全部 XHR，收集 wiki/doclib/space 相关请求的 URL、请求体与响应。
    /// 用户在浏览器里点开「团队文档 → 知识库」即可；60 秒后自动汇总。
    /// </summary>
    public static async Task<LoginResult> ProbeWikiAsync(string cookie, Action<string>? log)
    {
        var exe = FindBrowser();
        if (exe == null) return new LoginResult { Ok = false, Message = "未找到 Edge/Chrome" };
        var port = FreePort();
        var profile = Path.Combine(Path.GetTempPath(), "wpsmount-wikiprobe-" + Guid.NewGuid().ToString("N"));
        CdpSession? browser = null, page = null;
        var hits = new List<string>();
        var bodies = new List<string>();
        var pendingIds = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(); // requestId -> url
        var evtLock = new object();
        try
        {
            browser = await OpenBrowserAsync(exe, "about:blank", port, profile, headless: false, log);
            var listText = await new HttpClient { Timeout = TimeSpan.FromSeconds(3) }
                .GetStringAsync($"http://127.0.0.1:{port}/json");
            var targets = JsonNode.Parse(listText) as JsonArray;
            var ws = targets?.FirstOrDefault(t => t?["type"]?.GetValue<string>() == "page")?["webSocketDebuggerUrl"]?.GetValue<string>()
                     ?? throw new WpsException("找不到页面目标");
            page = await CdpSession.ConnectAsync(ws);

            page.OnEvent = evt =>
            {
                try
                {
                    var method = evt["method"]?.GetValue<string>() ?? "";
                    if (method == "Network.requestWillBeSent")
                    {
                        var p = evt["params"] as JsonObject;
                        var url = p?["request"]?["url"]?.GetValue<string>() ?? "";
                        var reqId = p?["requestId"]?.GetValue<string>() ?? "";
                        var hit = url.Contains("/wiki/api") || url.Contains("doclib") ||
                                  url.Contains("/space") || url.Contains("groups/");
                        if (hit && reqId.Length > 0)
                        {
                            pendingIds[reqId] = url;
                            var post = p?["request"]?["postData"]?.GetValue<string>() ?? "";
                            lock (evtLock)
                                hits.Add("REQ " + (p?["request"]?["method"]?.GetValue<string>() ?? "GET") + " " + url +
                                         (post.Length > 0 ? "\n    请求体: " + Trunc(post, 300) : ""));
                        }
                    }
                    else if (method == "Network.loadingFinished")
                    {
                        var reqId = evt["params"]?["requestId"]?.GetValue<string>() ?? "";
                        if (reqId.Length > 0 && pendingIds.TryRemove(reqId, out var url))
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    var r = await page.CallAsync("Network.getResponseBody",
                                        new JsonObject { ["requestId"] = reqId });
                                    var b64 = r["base64Encoded"]?.GetValue<bool>() ?? false;
                                    var body = r["body"]?.GetValue<string>() ?? "";
                                    if (b64) body = Encoding.UTF8.GetString(Convert.FromBase64String(body));
                                    lock (evtLock) bodies.Add("RESP " + url + "\n    " + Trunc(body, 800));
                                }
                                catch { }
                            });
                        }
                    }
                }
                catch { }
            };

            await page.CallAsync("Network.enable");
            // 注入登录 Cookie：页面后续请求自动带上（无需浏览器内重新登录）
            var headers = new JsonObject { ["Cookie"] = cookie };
            await page.CallAsync("Network.setExtraHTTPHeaders", new JsonObject { ["headers"] = headers });
            await page.CallAsync("Page.navigate", new JsonObject { ["url"] = LoginUrl("business") });
            log?.Invoke("浏览器已打开 WPS 云文档（已注入登录态）。请在浏览器里点开「团队文档 → 知识库」，60 秒内自动记录……");
            await Task.Delay(60000);
            log?.Invoke("收集完成，汇总如下：");
            return new LoginResult
            {
                Ok = hits.Count > 0,
                Message = string.Join("\n", hits.Concat(bodies).Take(60)),
            };
        }
        catch (Exception ex)
        {
            return new LoginResult { Ok = false, Message = "抓包异常：" + ex.Message };
        }
        finally
        {
            page?.Dispose();
            browser?.Dispose();
            CleanupBrowser();
            try { Directory.Delete(profile, true); } catch { }
        }
    }
}
