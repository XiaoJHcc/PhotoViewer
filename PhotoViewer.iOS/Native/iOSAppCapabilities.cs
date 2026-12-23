using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 构建期发行能力：标准版不含 DINO/相似聚类，AI 版保留；不做运行时切换。
/// </summary>
internal static class iOSAppCapabilities
{
#if PHOTOVIEWER_DINO
    internal const bool HasDino = true;
#else
    internal const bool HasDino = false;
#endif

#if PHOTOVIEWER_DINO
    internal static string DiagnosticName => Strings.Tools.DiagDinoTitle;
    internal static string DiagnosticSymbol => AppleSymbolNames.ForBadge(AppleSymbolNames.Tools.Dino);
    internal static UIColor DiagnosticBadgeColor => UIColor.SystemPink;
#else
    internal static string DiagnosticName => Strings.Tools.DiagCvTitle;
    internal static string DiagnosticSymbol => AppleSymbolNames.ForBadge(AppleSymbolNames.Tools.Cv);
    internal static UIColor DiagnosticBadgeColor => UIColor.SystemTeal;
#endif

    internal const string EditionName = HasDino ? "AI" : "standard";
}
