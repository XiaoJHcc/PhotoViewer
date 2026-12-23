using Android.Graphics;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Android.Native;

internal static class AndroidAppCapabilities
{
#if PHOTOVIEWER_DINO
    internal const bool HasDino = true;
    internal const string EditionName = "ai";

    /// <summary>诊断工具页名（EDITION-04）。</summary>
    internal static string DiagnosticName => Strings.Tools.DiagDinoTitle;
    internal static string DiagnosticIcon => AndroidIcons.ToolsDino;
    internal static (Color Background, Color Foreground) DiagnosticBadge => AndroidUiTheme.CategoryBadgePink;
#else
    internal const bool HasDino = false;
    internal const string EditionName = "standard";

    /// <summary>诊断工具页名（EDITION-04）。</summary>
    internal static string DiagnosticName => Strings.Tools.DiagCvTitle;
    internal static string DiagnosticIcon => AndroidIcons.ToolsCv;
    internal static (Color Background, Color Foreground) DiagnosticBadge => AndroidUiTheme.CategoryBadgeTeal;
#endif
}
