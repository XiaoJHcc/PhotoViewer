#nullable enable

using System.Globalization;
using System.Text;

namespace PhotoViewer.Core.Design;

/// <summary>
/// 中文与拉丁字母/数字交界处的平台光学间距模式（COPY-04）。
/// Apple（macOS / iOS）由 CoreText 原生自动留白，保持 <see cref="None"/>；
/// Windows 与 Android 在启动时设为 <see cref="ThinSpace"/>，自动插入 U+2009 窄空格以对齐 Apple 视觉密度。
/// </summary>
public enum CjkAutoSpacingMode
{
    /// <summary>不插入额外间距字符（Apple 平台及规范字符串测试默认）。</summary>
    None = 0,

    /// <summary>在中文字符与 ASCII 字母/数字交界处插入 Unicode 窄空格（U+2009）。</summary>
    ThinSpace = 1,
}

/// <summary>
/// 全局文案令牌运行时（COPY-04 / COPY-05 / COPY-06）。
/// 负责按语言回退链查询 <see cref="GeneratedStringTables"/>、执行单遍具名占位符替换、复数选择与平台中英数光学间距。
/// </summary>
public static class StringCatalog
{
    private const char ThinSpaceChar = '\u2009';
    private static string? _explicitLocale;

    /// <summary>跟随系统语言的设置值。</summary>
    public const string SystemLocalePreference = "system";

    /// <summary>默认回退语言标签。</summary>
    public static string DefaultLocale => GeneratedStringTables.DefaultLocale;

    /// <summary>当前生效语言是否为中文（zh-*）。</summary>
    public static bool IsChineseLocale => CurrentLocale.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    /// <summary>当前程序集内置支持的语言列表。</summary>
    public static IReadOnlyList<string> SupportedLocales => GeneratedStringTables.SupportedLocales;

    /// <summary>中英数光学间距模式；由平台启动入口配置。</summary>
    public static CjkAutoSpacingMode CjkAutoSpacing { get; set; } = CjkAutoSpacingMode.None;

    /// <summary>
    /// 当前生效的语言标签。未显式指定时按系统 <see cref="CultureInfo.CurrentUICulture"/> 匹配并回退到 <see cref="DefaultLocale"/>；
    /// 赋空串或 null 恢复跟随系统语言。
    /// </summary>
    public static string CurrentLocale
    {
        get => ResolveLocale(_explicitLocale ?? CultureInfo.CurrentUICulture.Name);
        set => _explicitLocale = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>按「精确匹配 → 基语言前缀匹配 → 默认语言」解析受支持的语言标签。</summary>
    public static string ResolveLocale(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            string trimmed = requested.Trim();
            if (GeneratedStringTables.Locales.ContainsKey(trimmed))
                return FindCanonicalLocale(trimmed);

            int dash = trimmed.IndexOf('-');
            string baseLang = dash > 0 ? trimmed[..dash] : trimmed;
            foreach (string candidate in GeneratedStringTables.SupportedLocales)
            {
                if (candidate.Equals(baseLang, StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith(baseLang + "-", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        return GeneratedStringTables.DefaultLocale;
    }

    /// <summary>归一化设置中的语言偏好；未知语言回退为跟随系统。</summary>
    public static string NormalizeLocalePreference(string? preference)
    {
        if (string.IsNullOrWhiteSpace(preference)) return SystemLocalePreference;
        string trimmed = preference.Trim();
        if (trimmed.Equals(SystemLocalePreference, StringComparison.OrdinalIgnoreCase))
            return SystemLocalePreference;

        foreach (string candidate in GeneratedStringTables.SupportedLocales)
        {
            if (candidate.Equals(trimmed, StringComparison.OrdinalIgnoreCase)) return candidate;
        }

        int dash = trimmed.IndexOf('-');
        string baseLang = dash > 0 ? trimmed[..dash] : trimmed;
        foreach (string candidate in GeneratedStringTables.SupportedLocales)
        {
            if (candidate.Equals(baseLang, StringComparison.OrdinalIgnoreCase)
                || candidate.StartsWith(baseLang + "-", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return SystemLocalePreference;
    }

    /// <summary>应用设置中的语言偏好；跟随系统时清除显式语言。</summary>
    public static void ApplyLocalePreference(string? preference)
    {
        string normalized = NormalizeLocalePreference(preference);
        _explicitLocale = normalized == SystemLocalePreference ? null : normalized;
    }

    /// <summary>读取无参数文案令牌并应用平台光学间距。</summary>
    public static string Get(string key)
    {
        string locale = CurrentLocale;
        string raw = LookupString(locale, key);
        return ApplyAutoSpacing(raw, locale);
    }

    /// <summary>按具名占位符格式化文案令牌并应用平台光学间距。</summary>
    public static string Format(string key, params (string Name, string Value)[] args)
    {
        string locale = CurrentLocale;
        string template = LookupString(locale, key);
        string formatted = ReplacePlaceholders(template, args);
        return ApplyAutoSpacing(formatted, locale);
    }

    /// <summary>按复数规则与具名占位符格式化文案令牌并应用平台光学间距。</summary>
    public static string FormatPlural(string key, int count, params (string Name, string Value)[] args)
    {
        string locale = CurrentLocale;
        string template = LookupPlural(locale, key, count);
        string formatted = ReplacePlaceholders(template, args);
        return ApplyAutoSpacing(formatted, locale);
    }

    /// <summary>
    /// 按当前 <see cref="CjkAutoSpacing"/> 对中文展示文本应用光学间距。
    /// 对非中文语言或 <see cref="CjkAutoSpacingMode.None"/> 原样返回且零分配。
    /// </summary>
    public static string ApplyAutoSpacing(string text, string? locale = null)
    {
        if (string.IsNullOrEmpty(text) || CjkAutoSpacing == CjkAutoSpacingMode.None)
            return text;

        string activeLocale = locale ?? CurrentLocale;
        if (!activeLocale.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return text;

        // 快路径：先扫一遍是否真的存在交界，避免无边界文本产生分配。
        int firstBoundary = -1;
        for (int i = 1; i < text.Length; i++)
        {
            if (NeedsOpticalGap(text[i - 1], text[i]))
            {
                firstBoundary = i;
                break;
            }
        }

        if (firstBoundary < 0)
            return text;

        var sb = new StringBuilder(text.Length + 4);
        sb.Append(text, 0, firstBoundary);
        sb.Append(ThinSpaceChar);
        sb.Append(text[firstBoundary]);
        for (int i = firstBoundary + 1; i < text.Length; i++)
        {
            if (NeedsOpticalGap(text[i - 1], text[i]))
                sb.Append(ThinSpaceChar);
            sb.Append(text[i]);
        }

        return sb.ToString();
    }

    private static string FindCanonicalLocale(string locale)
    {
        foreach (string candidate in GeneratedStringTables.SupportedLocales)
        {
            if (candidate.Equals(locale, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        return GeneratedStringTables.DefaultLocale;
    }

    private static string LookupString(string locale, string key)
    {
        if (GeneratedStringTables.Locales.TryGetValue(locale, out var table)
            && table.TryGetValue(key, out string? value))
        {
            return value;
        }

        if (GeneratedStringTables.Locales.TryGetValue(GeneratedStringTables.DefaultLocale, out var fallback)
            && fallback.TryGetValue(key, out string? fallbackValue))
        {
            return fallbackValue;
        }

        throw new KeyNotFoundException($"未定义文案令牌：{key}");
    }

    private static string LookupPlural(string locale, string key, int count)
    {
        IReadOnlyDictionary<string, string>? forms = null;
        if (GeneratedStringTables.Plurals.TryGetValue(locale, out var table)
            && table.TryGetValue(key, out var localizedForms))
        {
            forms = localizedForms;
        }
        else if (GeneratedStringTables.Plurals.TryGetValue(GeneratedStringTables.DefaultLocale, out var fallbackTable)
                 && fallbackTable.TryGetValue(key, out var fallbackForms))
        {
            forms = fallbackForms;
        }

        if (forms == null)
            throw new KeyNotFoundException($"未定义复数文案令牌：{key}");

        if (!locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            && count == 1
            && forms.TryGetValue("one", out string? oneForm))
        {
            return oneForm;
        }

        if (forms.TryGetValue("other", out string? otherForm))
            return otherForm;

        throw new KeyNotFoundException($"复数文案令牌缺少 other 形态：{key}");
    }

    private static string ReplacePlaceholders(string template, (string Name, string Value)[] args)
    {
        if (args.Length == 0 || !template.Contains('{'))
            return template;

        var sb = new StringBuilder(template.Length + 16);
        int i = 0;
        while (i < template.Length)
        {
            if (template[i] == '{')
            {
                int close = template.IndexOf('}', i + 1);
                if (close > i + 1)
                {
                    ReadOnlySpan<char> name = template.AsSpan(i + 1, close - i - 1);
                    bool matched = false;
                    for (int a = 0; a < args.Length; a++)
                    {
                        if (name.Equals(args[a].Name.AsSpan(), StringComparison.Ordinal))
                        {
                            sb.Append(args[a].Value ?? string.Empty);
                            matched = true;
                            break;
                        }
                    }

                    if (matched)
                    {
                        i = close + 1;
                        continue;
                    }
                }
            }

            sb.Append(template[i]);
            i++;
        }

        return sb.ToString();
    }

    private static bool NeedsOpticalGap(char prev, char curr)
    {
        if (IsCjkIdeograph(prev) && IsAsciiAlphaNum(curr))
            return true;
        if ((IsAsciiAlphaNum(prev) || prev == '%') && IsCjkIdeograph(curr))
            return true;
        return false;
    }

    private static bool IsCjkIdeograph(char ch)
        => (ch >= '\u4E00' && ch <= '\u9FFF')
           || (ch >= '\u3400' && ch <= '\u4DBF')
           || (ch >= '\uF900' && ch <= '\uFAFF');

    private static bool IsAsciiAlphaNum(char ch)
        => (ch >= 'A' && ch <= 'Z')
           || (ch >= 'a' && ch <= 'z')
           || (ch >= '0' && ch <= '9');
}
