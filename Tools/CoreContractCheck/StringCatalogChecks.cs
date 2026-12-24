using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Settings;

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
            c.Equal("基语言前缀命中 en-US", "en-US", StringCatalog.ResolveLocale("en-GB"));
            c.Equal("语言偏好归一化", "en-US", StringCatalog.NormalizeLocalePreference("en-GB"));
            c.Equal("未知语言偏好回退跟随系统", StringCatalog.SystemLocalePreference,
                StringCatalog.NormalizeLocalePreference("fr-FR"));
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

            StringCatalog.CurrentLocale = "en-US";
            c.Equal("英文界面文案", "Settings", Strings.Settings.Title);
            c.Equal("英文单数", "1 photo", Strings.Format.PhotoCount(1));
            c.Equal("英文复数", "12 photos", Strings.Format.PhotoCount(12));
            c.Equal("英文整句模板", "Unable to open: IMG_0001.HIF (file is invalid or damaged); try again",
                Strings.Pattern.FailureTargetReasonAdvice(
                    Strings.Action.OpenFile,
                    "IMG_0001.HIF",
                    Strings.Reason.FileCorrupted,
                    Strings.Advice.Retry));
            c.Equal("英文不使用中文光学间距", "1 photo", Strings.Format.PhotoCount(1));

            var wheel = AppGesture.FromMouse(new MouseGestureEx(MouseAction.WheelUp, GestureModifiers.Control));
            c.Equal("英文鼠标手势显示", "Ctrl Wheel Up", GestureDisplayText.Format(wheel, AppleMappingConfig.Default));
            c.Equal("英文空手势显示", "Not Set", GestureDisplayText.Format(null, AppleMappingConfig.Default));
            var tag = new MetadataTag
            {
                TagId = 0x8822,
                Name = "ExposureProgram",
                ChineseName = "曝光程序",
                Value = "Aperture-priority AE",
                ChineseValue = "A 光圈优先",
            };
            c.Equal("英文 EXIF 不返回中文名", null, tag.DisplayChineseName);
            c.Equal("英文 EXIF 返回原始英文值", "Aperture-priority AE", tag.DisplayValue);

            StringCatalog.CurrentLocale = "zh-CN";
            c.Equal("中文鼠标手势显示", "Ctrl 滚轮上", GestureDisplayText.Format(wheel, AppleMappingConfig.Default));
            c.Equal("中文 EXIF 返回中文名", "曝光程序", tag.DisplayChineseName);
            c.Equal("中文 EXIF 返回中文值", "A 光圈优先", tag.DisplayValue);
        }
        finally
        {
            StringCatalog.CjkAutoSpacing = originalSpacing;
            StringCatalog.CurrentLocale = originalLocale;
        }
    }
}
