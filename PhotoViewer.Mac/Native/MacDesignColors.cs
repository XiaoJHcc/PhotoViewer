using AppKit;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Mac.Native;

/// <summary>把 <see cref="DesignTokens"/> 的 0xAARRGGBB 颜色令牌转成 AppKit 颜色，避免各壳重复手抄色值。</summary>
internal static class MacDesignColors
{
    private static readonly Dictionary<uint, NSColor> OpaqueColors = [];
    private static readonly Dictionary<uint, NSColor> AlphaColors = [];
    private static NSAppearance? _darkAquaAppearance;

    /// <summary>固定深色系统外观；复用同一个原生实例，避免每次创建视图重复分配。</summary>
    internal static NSAppearance DarkAqua => _darkAquaAppearance ??= NSAppearance.GetAppearance(NSAppearance.NameDarkAqua);

    /// <summary>按设计令牌的 0xAARRGGBB 布局创建 sRGB 颜色。</summary>
    /// <param name="argb">令牌颜色值。</param>
    /// <returns>对应的 AppKit 颜色。</returns>
    internal static NSColor Argb(uint argb)
    {
        if (OpaqueColors.TryGetValue(argb, out var cached)) return cached;
        var color = NSColor.FromRgba(
            (byte)(argb >> 16),
            (byte)(argb >> 8),
            (byte)argb,
            (byte)(argb >> 24));
        OpaqueColors[argb] = color;
        return color;
    }

    /// <summary>按设计令牌的 RGB 与独立透明度令牌创建颜色。</summary>
    /// <param name="argb">令牌颜色值（只取 RGB）。</param>
    /// <param name="alpha">透明度（0~1）。</param>
    /// <returns>对应的 AppKit 颜色。</returns>
    internal static NSColor Argb(uint argb, double alpha)
    {
        byte alphaByte = (byte)Math.Round(Math.Clamp(alpha, 0, 1) * byte.MaxValue);
        uint key = ((argb & 0x00FFFFFFu) << 8) | alphaByte;
        if (AlphaColors.TryGetValue(key, out var cached)) return cached;
        var color = NSColor.FromRgba(
            (byte)(argb >> 16),
            (byte)(argb >> 8),
            (byte)argb,
            alphaByte);
        AlphaColors[key] = color;
        return color;
    }
}
