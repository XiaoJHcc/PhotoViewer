using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// 产品显示名取 .app 的 CFBundleDisplayName（构建期由根 Directory.Build.props 的
/// PhotoViewerDisplayName 写入中间 Info.plist），产品名唯一取自系统包信息；
/// 诊断页文案与图标按编译能力区分标准版与 AI 版，语义统一取自 Design/icons.json。
/// </summary>
internal static class MacProductInfo
{
    public static string DisplayName { get; } = ResolveDisplayName();

    private static string ResolveDisplayName()
    {
        if (NSBundle.MainBundle.InfoDictionary?["CFBundleDisplayName"] is NSString displayName && displayName.Length > 0)
        {
            return displayName;
        }

#if PHOTOVIEWER_DINO
        return Strings.App.NameAi;
#else
        return Strings.App.NameStandard;
#endif
    }

#if PHOTOVIEWER_DINO
    public static string DiagnosticName => Strings.Tools.DiagDinoTitle;
    public static string DiagnosticSymbol => AppleSymbolNames.ForBadge(AppleSymbolNames.Tools.Dino);
    public const string DiagnosticBadgeColor = "pink";
#else
    public static string DiagnosticName => Strings.Tools.DiagCvTitle;
    public static string DiagnosticSymbol => AppleSymbolNames.ForBadge(AppleSymbolNames.Tools.Cv);
    public const string DiagnosticBadgeColor = "teal";
#endif
}
