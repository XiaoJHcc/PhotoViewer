using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>
/// 照片视口的平台中立数学：适应缩放、锚点缩放、平移钳制、导航图几何与 100% 细节判定。
/// 只处理 double 与像素/点尺寸；宿主视图负责把结果换算成原生坐标类型并驱动重绘。
///
/// <para>视图区与适应区分离：照片始终可绘制在整个视图区上，<see cref="FitInsets"/> 在四边避让出
/// <b>适应区</b>——适应态照片只放进适应区、放大后的平移边界取适应区边缘（照片边缘最多拖到适应区边缘，
/// 与 <c>UIScrollView.contentInset</c> 同义），视口中心语义也一律取适应区中心。
/// 四边内边距为零时适应区就是整个视图，全部公式退化为引入适应区之前的写法。</para>
/// </summary>
public sealed class PhotoViewport
{
    /// <summary>默认导航图长边逻辑点（宽形态缩放指示器缩略图上限，<c>nav.longEdge</c>）。</summary>
    public const double DefaultNavigationLongEdge = DesignTokens.NavLongEdge;
    /// <summary>最小物理缩放倍率（<c>image.zoom.minScale</c>）。</summary>
    public const double MinPhysicalScale = DesignTokens.ImageZoomMinScale;
    /// <summary>最大物理缩放倍率（<c>image.zoom.maxScale</c>）。</summary>
    public const double MaxPhysicalScale = DesignTokens.ImageZoomMaxScale;

    private double _navigationLongEdge = DefaultNavigationLongEdge;
    private double _relativePanX;
    private double _relativePanY;

    /// <summary>视图可用宽度（逻辑点）。</summary>
    public double ViewWidth { get; private set; }
    /// <summary>视图可用高度（逻辑点）。</summary>
    public double ViewHeight { get; private set; }
    /// <summary>主图适应区相对视图四边的内边距（逻辑点，非负）。</summary>
    public EdgeInsets FitInsets { get; private set; }
    /// <summary>视图物理倍率（Retina 2.0 等）。</summary>
    public double BackingScale { get; private set; } = 1;
    /// <summary>源像素宽度（未应用 EXIF 方向）。</summary>
    public int SourceWidth { get; private set; }
    /// <summary>源像素高度（未应用 EXIF 方向）。</summary>
    public int SourceHeight { get; private set; }
    /// <summary>EXIF 方向码，1 表示未旋转。</summary>
    public int Orientation { get; private set; } = 1;
    /// <summary>当前 GPU 纹理宽度（未应用 EXIF 方向）；0 表示没有纹理。</summary>
    public int TextureWidth { get; private set; }
    /// <summary>图像像素到视图点的当前缩放（点/像素）。</summary>
    public double Scale { get; private set; } = 1;
    /// <summary>照片中心相对视图中心的横向偏移（逻辑点）。</summary>
    public double PanX { get; private set; }
    /// <summary>照片中心相对视图中心的纵向偏移（逻辑点）。</summary>
    public double PanY { get; private set; }
    /// <summary>是否处于适应状态。</summary>
    public bool IsFit { get; private set; } = true;
    /// <summary>缩放是否跟随对焦点（无锚点的键盘放大）。</summary>
    public bool FollowsFocus { get; private set; }
    /// <summary>归一化对焦点横坐标；无对焦点时为 null。</summary>
    public double? FocusX { get; private set; }
    /// <summary>归一化对焦点纵坐标；无对焦点时为 null。</summary>
    public double? FocusY { get; private set; }

    /// <summary>显示朝向的逻辑图像宽（像素）。</summary>
    public double ImageWidth => Orientation >= 5 ? SourceHeight : SourceWidth;
    /// <summary>显示朝向的逻辑图像高（像素）。</summary>
    public double ImageHeight => Orientation >= 5 ? SourceWidth : SourceHeight;
    /// <summary>源像素对屏幕物理像素的倍率。</summary>
    public double PhysicalScale => Scale * BackingScale;
    /// <summary>适应区宽（逻辑点）：视图宽减去左右内边距；内边距为零时等于视图宽，下限 1 点。</summary>
    public double FitWidth => FitInsets.Left + FitInsets.Right > 0
        ? Math.Max(1, ViewWidth - FitInsets.Left - FitInsets.Right)
        : ViewWidth;
    /// <summary>适应区高（逻辑点）：视图高减去上下内边距；内边距为零时等于视图高，下限 1 点。</summary>
    public double FitHeight => FitInsets.Top + FitInsets.Bottom > 0
        ? Math.Max(1, ViewHeight - FitInsets.Top - FitInsets.Bottom)
        : ViewHeight;
    /// <summary>适应区中心相对视图中心的横向偏移（左内边距大于右时为正）。</summary>
    public double FitCenterX => (FitInsets.Left - FitInsets.Right) / 2;
    /// <summary>适应区中心相对视图中心的纵向偏移（上内边距大于下时为正）。</summary>
    public double FitCenterY => (FitInsets.Top - FitInsets.Bottom) / 2;
    /// <summary>当前视图尺寸下照片恰好放进适应区的缩放（逻辑点/图像像素）。</summary>
    public double FitScale => ImageWidth > 0 && ImageHeight > 0
        ? Math.Min(FitWidth / ImageWidth, FitHeight / ImageHeight)
        : 1;
    /// <summary>当前全分辨率细节需求，包括代理覆盖不足的放大。</summary>
    public bool NeedsFull => !IsFit && (PhysicalScale >= 1
        || (TextureWidth > 0 && PhysicalScale > (double)TextureWidth / Math.Max(1, SourceWidth)));

    /// <summary>视口中心（适应区中心）对应的归一化图像点（显示朝向 0–1 区间）；无图像时为视口中心。</summary>
    public (double U, double V) CenterUV
    {
        get
        {
            double width = ImageWidth * Scale, height = ImageHeight * Scale;
            if (width <= 0 || height <= 0) return (.5, .5);
            return (.5 - (PanX - FitCenterX) / width, .5 - (PanY - FitCenterY) / height);
        }
    }

    /// <summary>
    /// 视口中心是否落在对焦点附近（两轴归一化偏差均小于 <c>image.focus.followTolerance</c>）。
    /// 每次移动/缩放后重算，供切图时决定"跟随新照片对焦点"还是"保持同一归一化位置"。
    /// </summary>
    public bool IsViewCenteredOnFocusPoint
    {
        get
        {
            if (IsFit || FocusX is not { } focusX || FocusY is not { } focusY) return false;
            var (u, v) = CenterUV;
            double tolerance = DesignTokens.ImageFocusFollowTolerance;
            return Math.Abs(u - focusX) < tolerance && Math.Abs(v - focusY) < tolerance;
        }
    }

    /// <summary>导航图长边逻辑点（默认取 <see cref="DefaultNavigationLongEdge"/>；手机形态可设为更紧凑的长边）。</summary>
    public double NavigationLongEdge
    {
        get => _navigationLongEdge;
        set => _navigationLongEdge = value > 0 ? value : DefaultNavigationLongEdge;
    }

    /// <summary>导航图逻辑点尺寸：按 <see cref="NavigationLongEdge"/> 与显示朝向照片比例缩小，不补方形衬边；无照片时为方形占位。</summary>
    public (double Width, double Height) NavigationSize
    {
        get
        {
            double edge = _navigationLongEdge;
            double imageWidth = ImageWidth, imageHeight = ImageHeight;
            if (imageWidth <= 0 || imageHeight <= 0) return (edge, edge);
            double factor = edge / Math.Max(imageWidth, imageHeight);
            return (imageWidth * factor, imageHeight * factor);
        }
    }

    /// <summary>导航图内的可见区域（导航图逻辑点坐标）：可见范围取适应区；缩放小于适应时退化为整幅照片。</summary>
    public (double X, double Y, double Width, double Height) NavigationViewport
    {
        get
        {
            var (navigationWidth, navigationHeight) = NavigationSize;
            double displayedWidth = Math.Max(1, ImageWidth * Scale), displayedHeight = Math.Max(1, ImageHeight * Scale);
            var (u, v) = CenterUV;
            var horizontal = NavigationAxis(navigationWidth, FitWidth / displayedWidth, u);
            var vertical = NavigationAxis(navigationHeight, FitHeight / displayedHeight, v);
            return (horizontal.Offset, vertical.Offset, horizontal.Extent, vertical.Extent);
        }
    }

    /// <summary>记录适应区四边内边距；只记录几何，不改变缩放与平移，由调用方随后选择重新适应或钳制平移。</summary>
    /// <param name="insets">四边内边距（逻辑点，负值按 0）。</param>
    public void SetFitInsets(EdgeInsets insets)
    {
        FitInsets = new EdgeInsets(
            Math.Max(0, insets.Left),
            Math.Max(0, insets.Top),
            Math.Max(0, insets.Right),
            Math.Max(0, insets.Bottom));
    }

    /// <summary>设置有对焦点的归一化位置；两个分量都传 null 表示当前照片没有对焦点。</summary>
    /// <param name="x">归一化横坐标。</param>
    /// <param name="y">归一化纵坐标。</param>
    public void SetFocus(double? x, double? y)
    {
        FocusX = x;
        FocusY = y;
    }

    /// <summary>更新视图可用尺寸与物理倍率；非适应状态下按倍率变化换算缩放，随后由调用方选择重新适应或钳制平移。</summary>
    /// <param name="width">视图宽度（逻辑点）。</param>
    /// <param name="height">视图高度（逻辑点）。</param>
    /// <param name="backingScale">视图物理倍率。</param>
    public void ResizeView(double width, double height, double backingScale)
    {
        if (!IsFit) Scale *= BackingScale / backingScale;
        BackingScale = backingScale;
        ViewWidth = width;
        ViewHeight = height;
    }

    /// <summary>替换照片纹理前记录相对平移（以适应区中心为基准），供新纹理就绪后还原视口位置。</summary>
    public void BeginImageChange()
    {
        _relativePanX = (PanX - FitCenterX) / Math.Max(1, ImageWidth);
        _relativePanY = (PanY - FitCenterY) / Math.Max(1, ImageHeight);
    }

    /// <summary>应用新照片的源尺寸、方向与纹理宽度，并按当前状态归位：适应 / 跟随对焦 / 还原相对平移。</summary>
    /// <param name="sourceWidth">源像素宽（未应用 EXIF 方向）。</param>
    /// <param name="sourceHeight">源像素高（未应用 EXIF 方向）。</param>
    /// <param name="orientation">EXIF 方向码。</param>
    /// <param name="textureWidth">实际纹理宽度。</param>
    public void ApplyImage(int sourceWidth, int sourceHeight, int orientation, int textureWidth)
    {
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        Orientation = orientation;
        TextureWidth = textureWidth;
        if (IsFit) FitToView();
        else if (FollowsFocus && FocusX.HasValue && FocusY.HasValue) CenterFocus();
        else
        {
            PanX = FitCenterX + _relativePanX * ImageWidth;
            PanY = FitCenterY + _relativePanY * ImageHeight;
            ClampPan();
        }
    }

    /// <summary>同一张照片的纹理替换（代理 ↔ Full 热替换）：只更新纹理宽度并复核细节需求，绝不改动缩放/平移/适应状态。</summary>
    /// <param name="textureWidth">新纹理宽度（未应用 EXIF 方向）；0 表示没有纹理。</param>
    public void ApplyTexture(int textureWidth) => TextureWidth = textureWidth;

    /// <summary>纹理被移除（无照片）时清除纹理宽度；保留上一次源尺寸供导航图占位，与移除前的行为一致。</summary>
    public void ClearTexture() => TextureWidth = 0;

    /// <summary>适应适应区，保持照片比例并在物理像素超采样代理上绘制。</summary>
    public void FitToView()
    {
        IsFit = true;
        FollowsFocus = false;
        if (ImageWidth > 0 && ImageHeight > 0) Scale = FitScale;
        PanX = FitCenterX;
        PanY = FitCenterY;
    }

    /// <summary>
    /// 在适应与物理 100% 间切换：已放大 → 回适应；
    /// 处于适应态时无锚点且照片有对焦点 → 以对焦点为中心放大到物理 100% 并开启跟随对焦，
    /// 否则以锚点（无锚点取适应区中心）为不动点放大到物理 100%。
    /// </summary>
    /// <param name="anchor">视图坐标锚点；null 表示使用对焦点或适应区中心。</param>
    public void ToggleFit((double X, double Y)? anchor)
    {
        if (!IsFit)
        {
            FitToView();
            return;
        }
        // IMAGE-02：适应倍率已达物理 100% 以上（小图、RAW 内嵌预览）时保持适应，不缩到比适应更小。
        if (FitScale * BackingScale >= 1)
        {
            FitToView();
            return;
        }
        if (anchor == null && FocusX.HasValue && FocusY.HasValue)
        {
            Scale = 1 / BackingScale;
            IsFit = false;
            FollowsFocus = true;
            CenterFocus();
            return;
        }
        var point = anchor ?? (ViewWidth / 2 + FitCenterX, ViewHeight / 2 + FitCenterY);
        ZoomTo(1 / BackingScale, point.X, point.Y);
    }

    /// <summary>按物理倍率缩放并把显示朝向的归一化点移到视口中心（细节预览双击用）。</summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    /// <param name="physicalScale">目标物理倍率（1 = 源像素对屏幕物理像素 1:1）。</param>
    public void FocusOnPoint(double u, double v, double physicalScale)
    {
        Scale = physicalScale / BackingScale;
        IsFit = false;
        FollowsFocus = false;
        PanX = FitCenterX + (.5 - u) * ImageWidth * Scale;
        PanY = FitCenterY + (.5 - v) * ImageHeight * Scale;
        ClampPan();
    }

    /// <summary>
    /// 保持当前缩放，把显示朝向的归一化图像点移到视口中心（导航图拖动定位）。
    /// 适应态下导航图不显示，直接忽略。
    /// </summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    public void CenterOnNormalizedPoint(double u, double v)
    {
        if (IsFit)
        {
            return;
        }

        PanX = FitCenterX + (.5 - u) * ImageWidth * Scale;
        PanY = FitCenterY + (.5 - v) * ImageHeight * Scale;
        ClampPan();
        FollowsFocus = IsViewCenteredOnFocusPoint;
    }

    /// <summary>按比例放大或缩小，锚定指针或视口中心。</summary>
    /// <param name="factor">缩放倍率。</param>
    /// <param name="anchor">视图坐标锚点；null 表示适应区中心。</param>
    public void ZoomBy(double factor, (double X, double Y)? anchor)
        => ZoomTo(Scale * factor, anchor?.X ?? (ViewWidth / 2 + FitCenterX), anchor?.Y ?? (ViewHeight / 2 + FitCenterY));

    /// <summary>跳到预设物理倍率，避免 Retina 下将 100% 解释为 2×2 屏幕像素。</summary>
    /// <param name="scale">目标物理倍率。</param>
    public void ZoomToPhysical(double scale)
        => ZoomTo(scale / BackingScale, ViewWidth / 2 + FitCenterX, ViewHeight / 2 + FitCenterY);

    /// <summary>按视图点位移平移照片（拖动/触控板），跟随对焦在移动后按对焦容差重算并保持边缘钳制。</summary>
    /// <param name="deltaX">横向位移（逻辑点）。</param>
    /// <param name="deltaY">纵向位移（逻辑点）。</param>
    public void PanBy(double deltaX, double deltaY)
    {
        PanX += deltaX;
        PanY += deltaY;
        ClampPan();
        FollowsFocus = IsViewCenteredOnFocusPoint;
    }

    /// <summary>
    /// 宿主手势驱动（iOS 用 UIScrollView 提供回弹/惯性/捏合，把 zoomScale 与 contentOffset 换算后写入这里）：
    /// 缩放与平移一律按视口范围钳制，缩放贴合适应值即视为适应态，缩放上下限与锚点缩放共用同一令牌。
    /// 跟随对焦在每帧手势后按对焦容差重算。
    /// </summary>
    /// <param name="scale">图像像素到逻辑点的缩放。</param>
    /// <param name="panX">照片中心相对视图中心的横向偏移（逻辑点）。</param>
    /// <param name="panY">照片中心相对视图中心的纵向偏移（逻辑点）。</param>
    /// <param name="interactive">
    /// 是否来自用户手势（拖动/捏合）。只有用户移动/缩放才按对焦容差重估跟随对焦；
    /// 程序化缩放/切图重建派生出的状态不得清掉 <see cref="ToggleFit"/> 或 <see cref="ApplyImage"/> 刚做出的跟随决定
    /// （只在 Move/ZoomTo 里重估，程序化动画不经过它们）。
    /// </param>
    public void ApplyGestureView(double scale, double panX, double panY, bool interactive = true)
    {
        Scale = Math.Clamp(scale, MinPhysicalScale / BackingScale, MaxPhysicalScale / BackingScale);
        PanX = panX;
        PanY = panY;
        IsFit = Scale <= FitScale + 1e-6;
        ClampPan();
        if (interactive) FollowsFocus = IsViewCenteredOnFocusPoint;
    }

    /// <summary>当前缩放下两轴合法的平移区间（逻辑点，相对视图中心；小于适应区的轴上下界相等并居中于适应区）。</summary>
    public (double MinX, double MaxX, double MinY, double MaxY) PanBounds
    {
        get
        {
            var (minX, maxX) = AxisPanBounds(ImageWidth * Scale, ViewWidth, FitInsets.Left, FitInsets.Right, FitWidth);
            var (minY, maxY) = AxisPanBounds(ImageHeight * Scale, ViewHeight, FitInsets.Top, FitInsets.Bottom, FitHeight);
            return (minX, maxX, minY, maxY);
        }
    }

    /// <summary>
    /// 使照片边缘最多落在适应区边缘；小于适应区的轴居中于适应区。
    /// 两端内边距分别为 a/b 时，显示尺寸大于适应区的轴允许范围是 <c>[V/2−b−D/2, a−V/2+D/2]</c>，
    /// 即照片左/右（上/下）边缘正好被拖到适应区边缘。
    /// </summary>
    public void ClampPan()
    {
        var (minX, maxX, minY, maxY) = PanBounds;
        PanX = Math.Clamp(PanX, minX, maxX);
        PanY = Math.Clamp(PanY, minY, maxY);
    }

    /// <summary>把显示朝向的归一化图像点换算成视图坐标（逻辑点，顶边为原点）。</summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    /// <returns>视图坐标中的点。</returns>
    public (double X, double Y) ViewPoint(double u, double v)
    {
        double width = ImageWidth * Scale, height = ImageHeight * Scale;
        return (ViewWidth / 2 - width / 2 + PanX + u * width, ViewHeight / 2 - height / 2 + PanY + v * height);
    }

    /// <summary>按锚点计算缩放后的平移，限制缩放范围；缩放后按对焦容差重算跟随对焦。</summary>
    /// <param name="scale">目标点缩放。</param>
    /// <param name="anchorX">视图坐标锚点横坐标。</param>
    /// <param name="anchorY">视图坐标锚点纵坐标。</param>
    private void ZoomTo(double scale, double anchorX, double anchorY)
    {
        scale = Math.Clamp(scale, MinPhysicalScale / BackingScale, MaxPhysicalScale / BackingScale);
        double ratio = scale / Math.Max(.000001, Scale);
        PanX = anchorX - ViewWidth / 2 - (anchorX - ViewWidth / 2 - PanX) * ratio;
        PanY = anchorY - ViewHeight / 2 - (anchorY - ViewHeight / 2 - PanY) * ratio;
        Scale = scale;
        IsFit = false;
        ClampPan();
        FollowsFocus = IsViewCenteredOnFocusPoint;
    }

    /// <summary>以显示朝向的归一化对焦位置为视口中心（适应区中心），并约束边缘平移。</summary>
    private void CenterFocus()
    {
        if (FocusX is not { } focusX || FocusY is not { } focusY) return;
        PanX = FitCenterX + (.5 - focusX) * ImageWidth * Scale;
        PanY = FitCenterY + (.5 - focusY) * ImageHeight * Scale;
        ClampPan();
    }

    /// <summary>单轴平移合法区间：显示尺寸不大于适应区时退化为居中点，否则两端极限让照片边缘落在适应区边缘。</summary>
    /// <param name="displayed">该轴显示尺寸。</param>
    /// <param name="viewLength">该轴视图长度。</param>
    /// <param name="leading">前导内边距（左/上）。</param>
    /// <param name="trailing">尾随内边距（右/下）。</param>
    /// <param name="fitLength">该轴适应区长度。</param>
    /// <returns>该轴平移的上下界。</returns>
    private static (double Min, double Max) AxisPanBounds(double displayed, double viewLength, double leading, double trailing, double fitLength)
    {
        if (displayed <= fitLength)
        {
            double center = (leading - trailing) / 2;
            return (center, center);
        }
        return (viewLength / 2 - trailing - displayed / 2, leading - viewLength / 2 + displayed / 2);
    }

    /// <summary>把一条轴上的可见比例与中心比例换算成导航图内的偏移和长度，并钳制在导航图范围内。</summary>
    /// <param name="navigationExtent">导航图该轴长度。</param>
    /// <param name="visibleFraction">视口占照片的比例。</param>
    /// <param name="centerFraction">视口中心在照片内的比例。</param>
    /// <returns>导航图内的偏移与长度。</returns>
    private static (double Offset, double Extent) NavigationAxis(double navigationExtent, double visibleFraction, double centerFraction)
    {
        double extent = Math.Clamp(Math.Clamp(visibleFraction, 0, 1) * navigationExtent, Math.Min(1, navigationExtent), navigationExtent);
        double offset = centerFraction * navigationExtent - extent / 2;
        return (Math.Clamp(offset, 0, navigationExtent - extent), extent);
    }
}
