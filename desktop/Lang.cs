namespace WpsMount;

/// <summary>
/// 语言切换：XAML 文本走 Strings.zh/en.axaml 资源字典（DynamicResource 即时生效），
/// 代码里的用户可见文本用 T(zh, en) 内联双语。配置键 language（zh/en）。
/// </summary>
public static class Lang
{
    public static string Code { get; private set; } = "zh";

    /// <summary>代码内联双语：T("中文", "English")。</summary>
    public static string T(string zh, string en) => Code == "en" ? en : zh;

    /// <summary>应用语言（切换资源字典，DynamicResource 绑定即时刷新）。</summary>
    public static void Apply(string code)
    {
        Code = code == "en" ? "en" : "zh";
        if (Avalonia.Application.Current?.Resources is { } res)
        {
            var dict = (Avalonia.Controls.ResourceDictionary)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
                new Uri($"avares://WpsMount/Strings.{Code}.axaml"));
            res.MergedDictionaries.Clear();
            res.MergedDictionaries.Add(dict);
        }
    }
}
