using System.Text.Json.Nodes;

namespace WpsMount;

public sealed record DepInfo(string Id, string License, string Current, string Latest, string Status);

/// <summary>
/// 更新通道：查询 NuGet 官方源，检查本程序所依赖的开源组件是否有新版本，
/// 结果推送回 UI（设置页列表 + 日志页）。
/// </summary>
public static class UpdateChecker
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public sealed record Dep(string Id, string License, bool UseAvaloniaFamily);

    public static readonly Dep[] Deps =
    [
        new("Avalonia", "MIT", true),
        new("Avalonia.Desktop", "MIT", true),
        new("Avalonia.Themes.Fluent", "MIT", true),
        new("Avalonia.Fonts.Inter", "MIT（Inter 字体: SIL OFL）", true),
        new("SkiaSharp", "MIT", false),
    ];

    public static string AvaloniaVersion =>
        typeof(Avalonia.Application).Assembly.GetName().Version?.ToString(3) ?? "未知";

    public static string SkiaVersion =>
        Type.GetType("SkiaSharp.SKBitmap, SkiaSharp")?.Assembly.GetName().Version?.ToString(3) ?? "未知";

    /// <summary>逐一查询各组件在 NuGet 上的最新稳定版并与当前版本比较；末尾探活本项目使用的逆向接口地址。</summary>
    public static async Task<List<DepInfo>> CheckAsync()
    {
        var result = new List<DepInfo>();
        foreach (var d in Deps)
        {
            var current = d.UseAvaloniaFamily ? AvaloniaVersion : SkiaVersion;
            try
            {
                var url = "https://api.nuget.org/v3-flatcontainer/" + d.Id.ToLowerInvariant() + "/index.json";
                using var resp = await Http.GetAsync(url);
                if (!resp.IsSuccessStatusCode)
                {
                    result.Add(new DepInfo(d.Id, d.License, current, "-", "查询失败（HTTP " + (int)resp.StatusCode + "）"));
                    continue;
                }
                var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync()) as JsonObject;
                string? latest = null;
                if (json?["versions"] is JsonArray arr)
                    foreach (var v in arr)
                    {
                        var s = v?.GetValue<string>();
                        if (s == null || s.Contains('-')) continue; // 跳过预发布版
                        latest = s;
                    }
                if (latest == null)
                {
                    result.Add(new DepInfo(d.Id, d.License, current, "-", "无可用版本"));
                    continue;
                }
                var cur = Version.TryParse(current, out var cv) ? cv : null;
                var lat = Version.TryParse(latest, out var lv) ? lv : null;
                var status = lat != null && cur != null && lat > cur
                    ? "有新版本"
                    : "已是最新";
                result.Add(new DepInfo(d.Id, d.License, current, latest, status));
            }
            catch (Exception ex)
            {
                result.Add(new DepInfo(d.Id, d.License, current, "-", "检查失败：" + ex.Message));
            }
        }

        // 本项目使用的逆向接口地址：探活（有响应即在线，不论状态码）
        foreach (var (name, url) in ApiEndpoints)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var req = new HttpRequestMessage(HttpMethod.Head, url + "/");
                using var resp = await Http.SendAsync(req, cts.Token);
                result.Add(new DepInfo(name, "逆向接口", url, "-", "在线（HTTP " + (int)resp.StatusCode + "）"));
            }
            catch (Exception ex)
            {
                result.Add(new DepInfo(name, "逆向接口", url, "-", "不可达：" + ex.Message));
            }
        }
        return result;
    }

    /// <summary>本项目逆向使用的 WPS 接口地址（探活展示，供一键升级通道一并检查）。</summary>
    public static readonly (string Name, string Url)[] ApiEndpoints =
    [
        ("WPS 企业接口 365.kdocs.cn", "https://365.kdocs.cn"),
        ("WPS 账号接口 account.kdocs.cn", "https://account.kdocs.cn"),
        ("WPS 个人接口 drive.kdocs.cn", "https://drive.kdocs.cn"),
    ];
}
