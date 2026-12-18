using System;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Shared;
using SkiaSharp;
using Windows.Foundation;
using Windows.UI;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 主图缩放指示器(导航图):右下角圆角缩略图 + 白色同心圆角可见框 + 内部底部缩放百分比
/// (设计见 IMAGE-06,几何与形态规格见共享 <see cref="NavigationIndicatorGeometry"/>)。
///
/// 缩略图本身即宿主外轮廓:无外框底色、无内边距,按连续圆角裁切并带轻柔投影;
/// 底部叠极轻渐暗保护层,白色可见框四角按容器同心圆角贴合缩略图外圆角,百分比叠在缩略图内部底部居中。
/// 缩略图由当前主图会话帧(线性 RGBA16F 或 8 位展示编码)经 Skia 缩到导航尺寸并转 sRGB8;
/// 8 位帧的大倍率缩小先走共享级联预滤波,只对导航尺寸的像素做绘制与色彩转换,不做全分辨率 CPU 转换。
/// 白框可拖动定位(IMAGE-06):按下视觉框内保留相对真实视口中心的抓取偏移,按在缩略图其他位置先把框心移到该点;
/// 滚轮仍冒泡给主图做缩放。
/// </summary>
internal sealed class WindowsNavigator : Grid
{
    private readonly Border _surface;
    private readonly Canvas _canvas;
    private readonly Image _image;
    private readonly Rectangle _scrim;
    private readonly Border _frame;
    private readonly TextBlock _percent;
    private DecodedImage? _source;
    private WriteableBitmap? _bitmap;
    private int _pixelWidth;
    private int _pixelHeight;
    private bool _dragging;
    private double _grabX;
    private double _grabY;
    private double _viewportX;
    private double _viewportY;
    private double _viewportWidth;
    private double _viewportHeight;
    /// <summary>上次重建缩略图时的 XamlRoot 光栅化比例;跨屏或系统缩放变化即重建。</summary>
    private double _rasterization;

    /// <summary>
    /// 创建导航图覆盖层。
    /// </summary>
    public WindowsNavigator()
    {
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(DesignTokens.NavMargin);
        Visibility = Visibility.Collapsed;
        // 无边框缩略图本体投影:ThemeShadow 需要宿主自身有 Z 轴偏移才会投射到后方的照片上。
        Shadow = new ThemeShadow();
        Translation = new Vector3(0, 0, 16);

        var style = NavigationIndicatorGeometry.Wide;

        _image = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };

        var scrimBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        scrimBrush.GradientStops.Add(new GradientStop
        {
            Offset = 0,
            Color = Color.FromArgb(0, 0, 0, 0),
        });
        scrimBrush.GradientStops.Add(new GradientStop
        {
            Offset = 1,
            Color = WindowsLayout.Token(DesignTokens.ColorNavScrim),
        });
        _scrim = new Rectangle
        {
            Fill = scrimBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };

        _frame = new Border
        {
            BorderBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorNavFrame)),
            BorderThickness = new Thickness(style.FrameThickness),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        // 白框配轻暗影,亮画面上仍能分辨出可见区域边界。
        _frame.Shadow = new ThemeShadow();
        _frame.Translation = new Vector3(0, 0, 8);

        // 透明底让整块缩略图（含圆角外的透明角）都参与命中测试，按在框外也能定位。
        _canvas = new Canvas
        {
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
        };
        _canvas.Children.Add(_image);
        _canvas.Children.Add(_scrim);
        _canvas.Children.Add(_frame);

        _percent = new TextBlock
        {
            FontSize = style.PercentFontSize,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorNavFrame)),
            TextAlignment = TextAlignment.Center,
            LineHeight = style.LabelHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            IsHitTestVisible = false,
        };
        Typography.SetNumeralAlignment(_percent, FontNumeralAlignment.Tabular);
        _canvas.Children.Add(_percent);

        _canvas.PointerPressed += OnPointerPressed;
        _canvas.PointerMoved += OnPointerMoved;
        _canvas.PointerReleased += OnPointerReleased;
        _canvas.PointerCanceled += (_, _) => Release();
        _canvas.PointerCaptureLost += (_, _) => Release();

        // 内层圆角裁切容器:透明底不留第二层底色,Border 的 CornerRadius 把缩略图裁成连续圆角。
        _surface = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            CornerRadius = new CornerRadius(style.CornerRadius),
            Child = _canvas,
        };
        Children.Add(_surface);
    }

    /// <summary>
    /// 当前显示的缩略图对应的会话帧;用于识别是否需要重建缩略图(换图或代理→Full 热替换)。
    /// </summary>
    public DecodedImage? Source => _source;

    /// <summary>导航图像素尺寸;未显示时为 <c>(0, 0)</c>,供定向验收断言。</summary>
    public (int Width, int Height) PixelSize => (_pixelWidth, _pixelHeight);

    /// <summary>可见框在导航图逻辑坐标内的位置与尺寸(逻辑单位);隐藏时为空。</summary>
    public Rect FrameBounds => new(Canvas.GetLeft(_frame), Canvas.GetTop(_frame), _frame.Width, _frame.Height);

    /// <summary>可见框四角独立圆角(容器同心,供验收核对)。</summary>
    internal CornerRadius FrameCornerRadius => _frame.CornerRadius;

    /// <summary>百分比文本(含 % 号)。</summary>
    public string PercentageText => _percent.Text;

    /// <summary>白框拖动请求：参数为显示朝向的归一化图像点，宿主据此把视口中心移过去。</summary>
    public Action<double, double>? CenterRequested { get; set; }

    /// <summary>是否正在拖动白框（验收与宿主判断用）。</summary>
    public bool IsDragging => _dragging;

    /// <summary>
    /// 按下导航图：框内按下保留抓取偏移，框外按下先把框心移到该点；返回是否开始拖动。
    /// </summary>
    /// <param name="x">导航图逻辑坐标 X。</param>
    /// <param name="y">导航图逻辑坐标 Y。</param>
    /// <returns>白框可见且尺寸有效时为 true。</returns>
    internal bool PressAt(double x, double y)
    {
        if (_frame.Visibility != Visibility.Visible || _viewportWidth <= 0 || _viewportHeight <= 0)
        {
            return false;
        }

        var frame = FrameBounds;
        if (frame.Width <= 0 || frame.Height <= 0)
        {
            return false;
        }

        bool inside = x >= frame.X && x <= frame.X + frame.Width
            && y >= frame.Y && y <= frame.Y + frame.Height;
        // 抓取偏移相对真实视口中心而非视觉框:高倍率下视觉框会被扩到最小边长并可能贴边，
        // 以真实视口为基准才能保证拖动中视口中心的相对位移与手指一致。
        _grabX = inside ? x - (_viewportX + _viewportWidth / 2) : 0;
        _grabY = inside ? y - (_viewportY + _viewportHeight / 2) : 0;
        _dragging = true;
        if (!inside)
        {
            DragTo(x, y);
        }

        return true;
    }

    /// <summary>把白框拖到导航图逻辑坐标 (x, y)，并把框心换算成归一化图像点上报。</summary>
    /// <param name="x">导航图逻辑坐标 X。</param>
    /// <param name="y">导航图逻辑坐标 Y。</param>
    internal void DragTo(double x, double y)
    {
        if (!_dragging)
        {
            return;
        }

        double width = _canvas.Width, height = _canvas.Height;
        double viewportWidth = _viewportWidth, viewportHeight = _viewportHeight;
        if (width <= 0 || height <= 0 || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        double centerX = x - _grabX;
        double centerY = y - _grabY;
        double left = Math.Clamp(centerX - viewportWidth / 2, 0, Math.Max(0, width - viewportWidth));
        double top = Math.Clamp(centerY - viewportHeight / 2, 0, Math.Max(0, height - viewportHeight));
        CenterRequested?.Invoke((left + viewportWidth / 2) / width, (top + viewportHeight / 2) / height);
    }

    /// <summary>结束拖动。</summary>
    internal void Release() => _dragging = false;

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_canvas).Position;
        if (!PressAt(point.X, point.Y))
        {
            return;
        }

        _canvas.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var point = e.GetCurrentPoint(_canvas).Position;
        DragTo(point.X, point.Y);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        Release();
        _canvas.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    /// <summary>
    /// 读取当前导航图缩略图的 BGRA8 像素(定向验收用:核对 EXIF 方向在缩略图上的实际朝向)。
    /// </summary>
    /// <returns>紧排像素;无缩略图时为 null。</returns>
    internal byte[]? ReadThumbnailPixels()
    {
        if (_bitmap == null || _pixelWidth <= 0 || _pixelHeight <= 0)
        {
            return null;
        }

        var bytes = new byte[_pixelWidth * _pixelHeight * 4];
        using var stream = _bitmap.PixelBuffer.AsStream();
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>缩略图像素宽(PBGRA 行宽按宽 × 4)。</summary>
    internal int ThumbnailPixelWidth => _pixelWidth;

    /// <summary>
    /// 更新导航图内容与几何:
    /// 会话帧、光栅化比例或目标像素尺寸变化时重建缩略图,其余情况只移动可见框、刷新百分比(拖动平移时每帧调用)。
    /// </summary>
    /// <param name="image">当前主图会话帧(线性 RGBA16F);null 表示无图。</param>
    /// <param name="navigationSize">导航图逻辑尺寸(长边 150,按显示朝向比例)。</param>
    /// <param name="viewport">可见框在导航图逻辑坐标内的位置与尺寸。</param>
    /// <param name="ratio">当前物理缩放(1.0 = 100%)。</param>
    public void Update(DecodedImage? image, (double Width, double Height) navigationSize, Rect viewport, double ratio)
    {
        if (image == null || navigationSize.Width <= 0 || navigationSize.Height <= 0)
        {
            Reset();
            return;
        }

        var style = NavigationIndicatorGeometry.Wide;
        double width = navigationSize.Width;
        double height = navigationSize.Height;
        _viewportX = viewport.X;
        _viewportY = viewport.Y;
        _viewportWidth = viewport.Width;
        _viewportHeight = viewport.Height;

        Width = width;
        Height = height;
        _surface.Width = width;
        _surface.Height = height;
        _canvas.Width = width;
        _canvas.Height = height;
        _image.Width = width;
        _image.Height = height;

        double scrimHeight = Math.Min(style.ScrimHeight, height);
        _scrim.Width = width;
        _scrim.Height = scrimHeight;
        Canvas.SetLeft(_scrim, 0);
        Canvas.SetTop(_scrim, height - scrimHeight);

        double labelInset = Math.Min(style.PercentHorizontalInset, width / 2);
        _percent.Width = Math.Max(0, width - labelInset * 2);
        _percent.Height = style.LabelHeight;
        _percent.FontSize = style.PercentFontSize;
        _percent.LineHeight = style.LabelHeight;
        Canvas.SetLeft(_percent, labelInset);
        Canvas.SetTop(_percent, Math.Max(0, height - style.LabelHeight - style.PercentBottomInset));

        // 缩略图按物理像素创建:XamlRoot 的 RasterizationScale 在跨屏或系统缩放后会变,
        // 此时源帧引用常常完全没变,所以必须连同目标像素尺寸一起参与重建判定。
        double raster = XamlRoot?.RasterizationScale ?? 1;
        var pixelWidth = Math.Max(1, (int)Math.Round(width * raster));
        var pixelHeight = Math.Max(1, (int)Math.Round(height * raster));
        if (!ReferenceEquals(_source, image) || _bitmap == null
            || _rasterization != raster || _pixelWidth != pixelWidth || _pixelHeight != pixelHeight)
        {
            SetThumbnail(image, raster, pixelWidth, pixelHeight);
            // 缩略图不可得时保持收起,不以空壳冒充当前位置。
            if (_bitmap == null)
            {
                return;
            }
        }

        // 视觉框:常规倍率下与真实视口一致;高倍率下以真实视口中心扩到最小视觉边长并钳制在缩略图内。
        var visual = NavigationIndicatorGeometry.ComputeVisualViewportRect(
            viewport.X, viewport.Y, viewport.Width, viewport.Height,
            width, height, style.FrameMinExtent);
        var radii = NavigationIndicatorGeometry.ComputeConcentricCornerRadii(
            visual, width, height, style.CornerRadius, style.FrameMinCornerRadius);
        _frame.Width = visual.Width;
        _frame.Height = visual.Height;
        Canvas.SetLeft(_frame, visual.X);
        Canvas.SetTop(_frame, visual.Y);
        _frame.CornerRadius = new CornerRadius(radii.TopLeft, radii.TopRight, radii.BottomRight, radii.BottomLeft);
        _frame.Visibility = Visibility.Visible;
        _percent.Text = $"{ratio * 100:0.##}%";
        Visibility = Visibility.Visible;
    }

    /// <summary>清空并隐藏(无图、适应态或设置关闭时)。</summary>
    public void Reset()
    {
        Release();
        _source = null;
        _bitmap = null;
        _image.Source = null;
        _percent.Text = string.Empty;
        _frame.Width = 0;
        _frame.Height = 0;
        _frame.Visibility = Visibility.Collapsed;
        _pixelWidth = 0;
        _pixelHeight = 0;
        _rasterization = 0;
        _viewportX = 0;
        _viewportY = 0;
        _viewportWidth = 0;
        _viewportHeight = 0;
        Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 把会话帧缩到导航图尺寸并转 sRGB8:按源帧实际编码与色彩空间包装后绘制到目标 sRGB 位图,
    /// EXIF 方向在绘制矩阵里应用。只对导航尺寸的像素做色彩转换,开销与照片分辨率无关;
    /// 8 位帧缩小时先按源朝向的目标尺寸做共享级联预滤波,方向矩阵仍按原始源图尺寸,
    /// 预滤波源映射回整幅源图坐标再缩放,所以整数取整与 EXIF 5–8 的宽高互换都不影响铺满度。
    /// 源像素是零拷贝包装,<c>fixed</c> pin 必须一直活到 <c>DrawImage</c> 返回。
    /// </summary>
    /// <param name="image">会话帧(线性 RGBA16F 或 8 位展示编码、未旋转)。</param>
    /// <param name="rasterization">当前 XamlRoot 光栅化比例(随缩略图像素尺寸一起缓存)。</param>
    /// <param name="pixelWidth">目标像素宽。</param>
    /// <param name="pixelHeight">目标像素高。</param>
    private unsafe void SetThumbnail(DecodedImage image, double rasterization, int pixelWidth, int pixelHeight)
    {
        _source = image;
        if (!image.TryAcquire())
        {
            Reset();
            return;
        }

        SKColorSpace? ownedColorSpace = null;
        try
        {
            var colorType = image.Encoding switch
            {
                PixelEncoding.RgbaF16 => SKColorType.RgbaF16,
                PixelEncoding.Rgba8 => SKColorType.Rgba8888,
                PixelEncoding.Bgra32 => SKColorType.Bgra8888,
                _ => throw new NotSupportedException($"导航图不支持像素编码 {image.Encoding}"),
            };
            var sourceSpace = ResolveSourceColorSpace(image, out ownedColorSpace);
            using var target = new SKBitmap(new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Bgra8888, SKAlphaType.Opaque, SKColorSpace.CreateSrgb()));
            var info = new SKImageInfo(image.Width, image.Height, colorType, SKAlphaType.Opaque, sourceSpace);
            fixed (byte* pixels = image.Pixels)
            {
                // FromPixels 不接管内存、只包装指针:pin 覆盖整个绘制过程,
                // 否则托管数组在 DrawImage 之前被 GC 移动,Skia 读到的就是失效地址;
                // 像素存活由 DecodedImage 的租约保证(finally 里归还)。
                using var source = SKImage.FromPixels(info, (IntPtr)pixels, image.Stride)
                    ?? throw new InvalidOperationException("导航图源帧无法包装为 Skia 图像");
                // 8 位帧的大倍率缩小先走共享级联预滤波；16F 帧不进预滤波，仍按原 Mitchell 口径绘制。
                // 预滤波目标是源朝向尺寸：EXIF 5–8 的显示朝向与源像素宽高互换。
                int prefilterWidth = image.Orientation >= 5 ? pixelHeight : pixelWidth;
                int prefilterHeight = image.Orientation >= 5 ? pixelWidth : pixelHeight;
                SkiaImageCodec.WithPrefilteredSource(source, prefilterWidth, prefilterHeight,
                    target.ColorType, effective =>
                {
                    using var canvas = new SKCanvas(target);
                    canvas.Clear(SKColors.Black);
                    // 方向矩阵按原始源图尺寸：预滤波只改采样密度，绘制再把预滤波源映射回整幅源图坐标，
                    // 宽高比与铺满度因此不受各级阶段尺寸取整影响。
                    var matrix = BuildOrientationMatrix(
                        image.Width, image.Height, image.Orientation, pixelWidth, pixelHeight);
                    canvas.Concat(in matrix);
                    var sampling = new SKSamplingOptions(SKCubicResampler.Mitchell);
                    canvas.DrawImage(effective,
                        SKRect.Create(0, 0, effective.Width, effective.Height),
                        SKRect.Create(0, 0, image.Width, image.Height),
                        sampling, new SKPaint { IsAntialias = true });
                });
            }

            _bitmap = WindowsImageAdapter.ToSource(pixelWidth, pixelHeight, target.GetPixelSpan());
            _image.Source = _bitmap;
            _pixelWidth = pixelWidth;
            _pixelHeight = pixelHeight;
            _rasterization = rasterization;
            Visibility = Visibility.Visible;
        }
        finally
        {
            ownedColorSpace?.Dispose();
            image.Release();
        }
    }

    private static readonly SKColorSpace SrgbSpace = SKColorSpace.CreateSrgb();
    private static readonly SKColorSpace LinearSrgbSpace = SKColorSpace.CreateSrgbLinear();
    private static readonly SKColorSpace DisplayP3Space = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
    private static readonly SKColorSpace AdobeRgbSpace = SKColorSpace.CreateRgb(
        new SKColorSpaceTransferFn(563f / 256f, 1, 0, 0, 0, 0, 0), SKColorSpaceXyz.AdobeRgb);

    private static SKColorSpace ResolveSourceColorSpace(DecodedImage image, out SKColorSpace? owned)
    {
        owned = null;
        return image.ColorSpace switch
        {
            PhotoViewer.Core.Imaging.ImageColorSpace.LinearSrgb => LinearSrgbSpace,
            PhotoViewer.Core.Imaging.ImageColorSpace.DisplayP3 => DisplayP3Space,
            PhotoViewer.Core.Imaging.ImageColorSpace.AdobeRgb => AdobeRgbSpace,
            PhotoViewer.Core.Imaging.ImageColorSpace.Icc when !image.IccProfile.IsEmpty =>
                owned = SKColorSpace.CreateIcc(image.IccProfile.Span) ?? SrgbSpace,
            _ => SrgbSpace,
        };
    }

    /// <summary>
    /// EXIF 方向的绘制矩阵:把源(未旋转)像素坐标映射到显示朝向的目标像素坐标,
    /// 与主图顶点着色器的 UV 置换口径一致(2..8 依次为镜像/翻转/转置/90°…)。
    /// </summary>
    /// <param name="sourceWidth">源图未旋转像素宽（始终是原始源尺寸，不随预滤波缩小）。</param>
    /// <param name="sourceHeight">源图未旋转像素高（始终是原始源尺寸）。</param>
    /// <param name="orientation">会话帧方向码。</param>
    /// <param name="targetWidth">目标像素宽。</param>
    /// <param name="targetHeight">目标像素高。</param>
    private static SKMatrix BuildOrientationMatrix(int sourceWidth, int sourceHeight, int orientation,
        int targetWidth, int targetHeight)
    {
        // 先按显示朝向铺满目标,再把源像素坐标映射进去:目标宽高已按方向交换。
        float scale = Math.Min(targetWidth / (float)(orientation >= 5 ? sourceHeight : sourceWidth),
            targetHeight / (float)(orientation >= 5 ? sourceWidth : sourceHeight));
        float drawnWidth = (orientation >= 5 ? sourceHeight : sourceWidth) * scale;
        float drawnHeight = (orientation >= 5 ? sourceWidth : sourceHeight) * scale;
        float offsetX = (targetWidth - drawnWidth) / 2;
        float offsetY = (targetHeight - drawnHeight) / 2;

        float width = drawnWidth;
        float height = drawnHeight;
        var matrix = orientation switch
        {
            2 => new SKMatrix(-scale, 0, offsetX + width, 0, scale, offsetY, 0, 0, 1),
            3 => new SKMatrix(-scale, 0, offsetX + width, 0, -scale, offsetY + height, 0, 0, 1),
            4 => new SKMatrix(scale, 0, offsetX, 0, -scale, offsetY + height, 0, 0, 1),
            5 => new SKMatrix(0, scale, offsetX, scale, 0, offsetY, 0, 0, 1),
            6 => new SKMatrix(0, -scale, offsetX + width, scale, 0, offsetY, 0, 0, 1),
            7 => new SKMatrix(0, -scale, offsetX + width, -scale, 0, offsetY + height, 0, 0, 1),
            8 => new SKMatrix(0, scale, offsetX, -scale, 0, offsetY + height, 0, 0, 1),
            _ => new SKMatrix(scale, 0, offsetX, 0, scale, offsetY, 0, 0, 1),
        };
        return matrix;
    }
}
