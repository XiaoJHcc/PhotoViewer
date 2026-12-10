using PhotoViewer.Core.Design;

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
    internal static string DiagnosticSubtitle => Strings.Tools.DiagDinoSubtitle;
#else
    internal static string DiagnosticName => Strings.Tools.DiagCvTitle;
    internal static string DiagnosticSubtitle => Strings.Tools.DiagCvSubtitle;
#endif

    internal const string EditionName = HasDino ? "AI" : "standard";
}
