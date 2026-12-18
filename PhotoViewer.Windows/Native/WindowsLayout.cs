using Windows.UI;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// Windows 设计令牌颜色转换助手：把 <c>DesignTokens</c> 的 <c>0xAARRGGBB</c> 颜色转换为 WinUI 颜色。
/// 几何、尺寸与配色取值直接引用 <c>DesignTokens</c> 与 <c>PhotoViewer.Shared</c> 共享几何常量。
/// </summary>
internal static class WindowsLayout
{
    /// <summary>把 <c>0xAARRGGBB</c> 设计令牌转换为 WinUI 颜色。</summary>
    /// <param name="argb">令牌颜色。</param>
    /// <returns>WinUI 颜色。</returns>
    internal static Color Token(uint argb) => Color.FromArgb(
        (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    /// <summary>把设计令牌颜色按不透明度叠加为自己（替代令牌里的独立 alpha 值）。</summary>
    /// <param name="argb">令牌颜色。</param>
    /// <param name="alpha">0–1 的不透明度。</param>
    /// <returns>带目标不透明度的 WinUI 颜色。</returns>
    internal static Color Token(uint argb, double alpha) => Color.FromArgb(
        (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255),
        (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
