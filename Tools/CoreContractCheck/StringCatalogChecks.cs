using PhotoViewer.Core.Design;

namespace CoreContractCheck;

/// <summary>
/// COPY-04 / COPY-05 / COPY-06：全局文案令牌运行时、语言回退与中英数光学间距契约。
/// </summary>
internal static class StringCatalogChecks
{
    public static void Run(Checks c)
    {
        c.Section("全局文案令牌与光学间距");

        var originalLocale = StringCatalog.CurrentLocale;
        var originalSpacing = StringCatalog.CjkAutoSpacing;
        try
        {
            StringCatalog.CurrentLocale = "zh-CN";
            StringCatalog.CjkAutoSpacing = CjkAutoSpacingMode.None;

            c.Equal("默认语言解析回退到 zh-CN", "zh-CN", StringCatalog.ResolveLocale("fr-FR"));
            c.Equal("基语言前缀命中 zh-CN", "zh-CN", StringCatalog.ResolveLocale("zh-Hans-CN"));
            c.Equal("复数格式器输出中文规范计数", "12张", Strings.Format.PhotoCount(12));
            c.Equal("星级格式器输出中文规范星级", "3星", Strings.Format.StarCount(3));
            c.Equal("None 模式不插入窄空格", "缺少XMP元数据，暂不支持新建", Strings.Reason.XmpMissingNoCreate);
            c.Equal("占位符单遍替换不二次展开", "无法打开：{reason}（文件损坏）",
                Strings.Pattern.FailureTargetReason(Strings.Action.OpenFile, "{reason}", "文件损坏"));

            // COPY-04：Windows / Android 启用的 ThinSpace 模式应与 Apple CoreText 1/8 em 边界一致。
            StringCatalog.CjkAutoSpacing = CjkAutoSpacingMode.ThinSpace;
            c.Equal("ThinSpace 在数字与中文间插入 U+2009", "12\u2009张", Strings.Format.PhotoCount(12));
            c.Equal("ThinSpace 在英文与中文两侧插入 U+2009", "缺少\u2009XMP\u2009元数据，暂不支持新建", Strings.Reason.XmpMissingNoCreate);
            c.Equal("ThinSpace 在 % 与中文间插入 U+2009", "超过\u20091600%\u2009的限制",
                StringCatalog.ApplyAutoSpacing("超过1600%的限制", "zh-CN"));
            c.Equal("ThinSpace 不在全角标点与英数间多插空格", "无法打开：IMG_0001.HIF（文件损坏）",
                Strings.Pattern.FailureTargetReason(Strings.Action.OpenFile, "IMG_0001.HIF", "文件损坏"));
            c.Equal("ThinSpace 不影响纯英文产品名", "PhotoViewer AI", Strings.App.NameAi);
            c.Equal("非中文语言不应用中文光学间距", "12张",
                StringCatalog.ApplyAutoSpacing("12张", "en-US"));
        }
        finally
        {
            StringCatalog.CjkAutoSpacing = originalSpacing;
            StringCatalog.CurrentLocale = originalLocale;
        }
    }
}
