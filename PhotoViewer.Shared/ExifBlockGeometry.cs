using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>
/// EXIF 块的平台中立几何（TOOLBAR-05）：一个深色圆角块内的项目尺寸、内边距、整块尺寸与逐项矩形。
/// 横排时块高取玻璃按钮边长、项目沿水平方向排布；竖排时列宽与玻璃按钮同宽、项目沿竖直方向排布。
/// 无衬底变体（宽形态列布局与手机横屏直接放在控制栏背景上）去掉块内边距，只剩项目与项距。
/// 宿主只负责把逐项矩形落到原生文本控件上。
/// </summary>
public static class ExifBlockGeometry
{
    /// <summary>横排每项宽（标签在上、数值在下，居中尾部截断）。</summary>
    public static double ItemWidth => DesignTokens.ToolbarExifItemWidth;

    /// <summary>竖排列宽（44 点，与玻璃按钮同宽）：宽形态列布局与手机横屏的 EXIF 列和星级、命令同轴。</summary>
    public static double ColumnWidth => DesignTokens.ShellGlassButtonSize;

    /// <summary>竖排时每项高。</summary>
    public static double ItemHeight => DesignTokens.ToolbarExifItemHeight;

    /// <summary>相邻项的间距。</summary>
    public static double ItemSpacing => DesignTokens.ToolbarExifItemSpacing;

    /// <summary>整块四周内边距。</summary>
    public static double Padding => DesignTokens.ToolbarExifPadding;

    /// <summary>横排块的交叉轴长度（与玻璃按钮边长一致）。</summary>
    public static double Thickness => DesignTokens.ShellGlassButtonSize;

    /// <summary>宽形态整块圆角（12，与大布局分析卡片内容区圆角一致）。</summary>
    public static double CornerRadius => DesignTokens.ToolbarExifCornerRadius;

    /// <summary>手机形态（竖屏带衬底）整块圆角（10，与小布局分析卡片内容区圆角一致）。</summary>
    public static double CompactCornerRadius => DesignTokens.ToolbarExifCompactCornerRadius;

    /// <summary>按主屏形态返回 EXIF 块圆角（<paramref name="compact"/> 对应手机形态）。</summary>
    public static double CornerRadiusFor(bool compact) => compact ? CompactCornerRadius : CornerRadius;

    /// <summary>
    /// 整块的固有尺寸：横排为「两侧内边距 + n 项宽 + (n−1) 项距」× 厚度；竖排为「列宽 + 两侧内边距」×
    /// 「两侧内边距 + n 项高 + (n−1) 项距」，列宽与玻璃按钮同宽。无衬底变体内边距为 0；无项时为零。
    /// </summary>
    /// <param name="count">EXIF 项数。</param>
    /// <param name="horizontal">项目是否横排。</param>
    /// <param name="bare">是否为无衬底变体（直接放在栏背景上，宽形态列布局与手机横屏控制栏）。</param>
    /// <returns>整块宽高。</returns>
    public static (double Width, double Height) Size(int count, bool horizontal, bool bare = false)
    {
        int items = Math.Max(0, count);
        if (items == 0) return (0, 0);
        double padding = PaddingOf(bare);
        if (horizontal)
        {
            double run = items * ItemWidth + (items - 1) * ItemSpacing;
            return (padding * 2 + run, Thickness);
        }
        double column = items * ItemHeight + (items - 1) * ItemSpacing;
        return (ColumnWidth + padding * 2, padding * 2 + column);
    }

    /// <summary>
    /// 单项矩形（相对整块左上角）：项目沿主轴从内边距起排、彼此相距 <see cref="ItemSpacing"/>。
    /// 整块主轴实际长度 <paramref name="blockMain"/> 可能短于固有长度（槽位挤压），此时各项等量收窄，
    /// 收窄量按平均分摊且不小于 0；长于固有长度时各项保持固有尺寸、不拉伸。索引越界返回零矩形。
    /// </summary>
    /// <param name="index">项目索引。</param>
    /// <param name="count">EXIF 项数。</param>
    /// <param name="horizontal">项目是否横排（横排为主轴 x，竖排为主轴 y）。</param>
    /// <param name="blockMain">整块沿主轴的实际长度（横排为宽，竖排为高）。</param>
    /// <param name="bare">是否为无衬底变体（内边距为 0）。</param>
    /// <returns>项目矩形。</returns>
    public static LayoutRect ItemRect(int index, int count, bool horizontal, double blockMain, bool bare = false)
    {
        int items = Math.Max(0, count);
        if (index < 0 || index >= items) return default;

        double padding = PaddingOf(bare);
        double intrinsic = horizontal ? ItemWidth : ItemHeight;
        double available = (blockMain - padding * 2 - (items - 1) * ItemSpacing) / items;
        double main = Math.Clamp(available, 0, intrinsic);
        double start = padding + index * (main + ItemSpacing);
        return horizontal
            ? new LayoutRect(start, 0, main, Thickness)
            : new LayoutRect(padding, start, ColumnWidth, main);
    }

    private static double PaddingOf(bool bare) => bare ? 0 : Padding;
}
