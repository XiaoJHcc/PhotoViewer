using AppKit;
using Foundation;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Shared;
using SkiaSharp;

namespace PhotoViewer.Mac.Native;

/// <summary>原生图标和小图工厂；命令语义映射在共享 <see cref="PhotoViewer.Apple.AppleSymbolNames"/>，不改变共享私用区字体字码。</summary>
public static class MacSymbols
{
    /// <summary>RATING-04：组级星级冲突的警示三角（语义同 rating.warning）。</summary>
    public static readonly string RatingConflict = IconCatalog.Apple(IconCatalog.RatingWarning);
    /// <summary>评分清零叉。</summary>
    public static readonly string RatingClear = IconCatalog.Apple(IconCatalog.RatingClear);
    /// <summary>评分空心星。</summary>
    public static readonly string RatingStar = IconCatalog.Apple(IconCatalog.RatingStar);
    /// <summary>评分实心星。</summary>
    public static readonly string RatingStarFilled = IconCatalog.Apple(IconCatalog.RatingStarFilled);
    /// <summary>照片占位图。</summary>
    public static readonly string PhotoPlaceholder = IconCatalog.Apple(IconCatalog.CommonPhotoPlaceholder);
    /// <summary>胶片卡片抖动图标（FILM-05）。</summary>
    public static readonly string FilmShake = IconCatalog.Apple(IconCatalog.FilmShake);
    private static readonly NSLocale LatinSymbolLocale = new("en");
    private static readonly Dictionary<string, NSImage> Symbols = new(StringComparer.Ordinal);
    private static readonly Dictionary<(string Name, IntPtr ColorHandle), (NSColor Color, NSImage Image)> TintedSymbols = [];
    /// <summary>取得稳定的系统符号，缺失时显式报告映射问题。</summary>
    public static NSImage Get(string name)
    {
        if (Symbols.TryGetValue(name, out var cached)) return cached;
        var image = NSImage.GetSystemSymbol(name, name) ?? throw new InvalidOperationException($"系统符号不可用：{name}");
        // 固定拉丁变体（如 textformat 恒为 Aa），避免中文系统自动替换为「格式」等汉字变体（ICON-03）。
        image = image.GetImage(LatinSymbolLocale) ?? image;
        image.Template = true;
        Symbols.Add(name, image);
        return image;
    }
    /// <summary>取得带单色着色的系统符号，同一符号与颜色复用一个原生图像。</summary>
    public static NSImage Get(string name, NSColor color)
    {
        var key = (name, color.Handle);
        if (TintedSymbols.TryGetValue(key, out var cached)) return cached.Image;
        using var tinted = NSImageSymbolConfiguration.Create(color);
        using var monochrome = NSImageSymbolConfiguration.CreateConfigurationPreferringMonochrome();
        using var config = tinted.Create(monochrome);
        var image = Get(name).GetImage(config)
            ?? throw new InvalidOperationException($"系统符号着色失败：{name}");
        TintedSymbols[key] = (color, image);
        return image;
    }

    /// <summary>
    /// 取得按设计点数配置的系统符号：字号由令牌给出，图像视图只按原尺寸承载
    /// （例如照片占位字形 film.card.placeholderGlyph.fontSize）。
    /// </summary>
    /// <param name="name">SF Symbol 名称。</param>
    /// <param name="pointSize">字形点数（设计令牌）。</param>
    public static NSImage Get(string name, double pointSize)
    {
        var image = Get(name).GetImage(
                NSImageSymbolConfiguration.Create((nfloat)pointSize, (double)NSFontWeight.Regular))
            ?? throw new InvalidOperationException($"系统符号配置失败：{name}");
        image.Template = true;
        return image;
    }

    /// <summary>创建原生方形图标按钮，尺寸与符号字号由调用点按用途传入设计令牌。</summary>
    /// <param name="symbol">SF Symbol 名称。</param>
    /// <param name="tooltip">悬停提示与读屏名称来源。</param>
    /// <param name="action">点击动作。</param>
    /// <param name="size">按钮边长。</param>
    /// <param name="glyphSize">符号字号。</param>
    /// <param name="border">是否使用系统边框。</param>
    public static NSButton Button(string symbol, string tooltip, Action action, double size, double glyphSize, bool border = true)
    {
        var button = new NSButton(new CoreGraphics.CGRect(0, 0, size, size))
        {
            Image = Get(symbol), ImagePosition = NSCellImagePosition.ImageOnly,
            BezelStyle = NSBezelStyle.TexturedRounded, Bordered = border, ToolTip = tooltip,
        };
        button.SymbolConfiguration = NSImageSymbolConfiguration.Create((nfloat)glyphSize, (double)NSFontWeight.Regular);
        button.Activated += (_, _) => action();
        return button;
    }
    /// <summary>把小图编码成带 sRGB 标签的 PNG，再交 NSImage 管理独立的像素生命周期。</summary>
    public static unsafe NSImage CreateThumbnail(DecodedImage source)
    {
        if (source.Encoding != PixelEncoding.Bgra32) throw new InvalidOperationException("胶片栏需要 BGRA8 缩略图");
        using var space = SKColorSpace.CreateSrgb();
        fixed (byte* pixels = source.Pixels)
        {
            using var pixmap = new SKPixmap(new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul, space), (IntPtr)pixels, source.Stride);
            using var encoded = pixmap.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidOperationException("缩略图编码失败");
            using var data = NSData.FromArray(encoded.ToArray());
            return new NSImage(data);
        }
    }
}
