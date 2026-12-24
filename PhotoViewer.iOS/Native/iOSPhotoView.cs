using CoreAnimation;
using CoreGraphics;
using Foundation;
using ObjCRuntime;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// iPad 主图宿主：共享 <see cref="MetalPhotoRenderer"/> 画在 CAMetalLayer 子层上，视口数学取共享 <see cref="PhotoViewport"/>。
///
/// <para>缩放/平移采用 UIKit 的标准照片缩放模式，**单一真源是 <see cref="UIScrollView"/> 的
/// zoomScale / contentOffset / contentInset**：透明缩放内容视图的尺寸只在 zoomScale=1 时写成"适应态显示尺寸"，
/// UIKit 在捏合时只改它的变换；视口变换在每个 DidZoom/Scrolled 回调里由滚动状态反算（<see cref="PullViewportFromScroll"/>）。
/// 程序化缩放（双击 / Fit 命令 / 键盘 / 细节预览定位）一律先由共享视口决定目标（<see cref="PhotoViewport.ToggleFit"/>、
/// ZoomToPhysical、FocusOnPoint），再由 <see cref="CADisplayLink"/> 按 <c>motion.image.zoom.duration</c>
/// 逐帧同步滚动视图（非动画写入）与 Metal 绘制——系统 <c>ZoomToRect(..., animated: true)</c> 只动画透明内容图层而不驱动
/// CAMetalLayer，会表现为无动画瞬切。</para>
///
/// <para>代理 ↔ Full 热替换（同一张照片、ImageSize 恒定）只换纹理，完全不碰滚动状态；照片身份或逻辑尺寸变化（切图，
/// 含方向码变化）沿用 <see cref="PhotoViewport.ApplyImage"/> 的切图语义：适应态重新适应、跟随对焦时
/// 保持倍率并居中到新照片对焦点、其余情况保持倍率与同一归一化中心点（不重置到适应态）。</para>
///
/// <para><see cref="SetFitInsets"/> 把窗口减去栏位与裸按钮后的避让交给适应区：滚动视图仍铺满 Bounds，
/// 内边距只进入 contentInset 与共享视口——适应态照片放进适应区，放大后的平移边界取适应区边缘（照片边缘最多拖到
/// 适应区边缘），程序化缩放的锚点取适应区中心。内边距为零时适应区就是整个视图，行为与引入适应区之前一致。</para>
/// </summary>
internal sealed class iOSPhotoView : UIView, IMemoryClient
{
    /// <summary>双击与键盘缩放允许的物理倍率上限（取共享视口上限）。</summary>
    private const double MaximumPhysicalScale = PhotoViewport.MaxPhysicalScale;
    /// <summary>主图诊断日志通道。</summary>
    private static readonly ILogger Logger = AppLog.For<iOSPhotoView>();
    /// <summary>zoomScale 与 1 的判定阈值：低于它视为适应态（与共享视口的适应判定同一量级）。</summary>
    private const double ZoomEpsilon = 1e-6;

    private readonly PhotoViewport _viewport = new();
    private readonly MetalPhotoRenderer _renderer;
    private readonly UIScrollView _scroll = new();
    /// <summary>缩放内容视图：尺寸 = 适应态显示尺寸（zoomScale=1 的基准），由 UIScrollView 缩放；没有它 UIKit 永远不会捏合缩放。</summary>
    private readonly UIView _zoomContent = new();
    private readonly SwipePanGestureRecognizer _swipe;
    private readonly UIPanGestureRecognizer _wheel;
    private readonly TrackpadSwipeSession _trackpadSwipe = new();
    private readonly UIPanGestureRecognizer _trackpadScroll;
    private readonly UITapGestureRecognizer _doubleTap;
    /// <summary>程序化缩放动画的显示链接目标（强引用保活，CADisplayLink 不 retain target）。</summary>
    private readonly DisplayLinkTarget _zoomTarget;
    private CADisplayLink? _zoomAnimation;
    private double _zoomStartTime;
    private double _zoomStartScale, _zoomStartPanX, _zoomStartPanY;
    private double _zoomEndScale, _zoomEndPanX, _zoomEndPanY;
    private bool _zoomEndFit;
    /// <summary>当前照片的未旋转源尺寸与 EXIF 方向；default 表示没有照片。</summary>
    private (int Width, int Height, int Orientation) _identity;
    /// <summary>已上屏照片的加载代际；缓存命中切图不经过空图，只能靠它与身份共同判定切图。</summary>
    private int _generation;
    /// <summary>已上传的展示产物引用：同一对象再次上屏（会话状态通知）时只重绘，不重复上传整张纹理。</summary>
    private DecodedImage? _textureSource;
    /// <summary>正在程序化写入滚动视图：期间忽略回调，写完统一派生一次，避免边写边读的反馈环。</summary>
    private bool _syncingScroll;
    /// <summary>滚动基准（contentSize / 缩放范围 / 内边距）是否已按当前照片与视口尺寸建立；首图早于布局上屏时为 false。</summary>
    private bool _scrollGeometryValid;
    /// <summary>主图适应区四边内边距（逻辑点）：照片仍画满视图，适应态只放进适应区、平移边界取适应区边缘。</summary>
    private UIEdgeInsets _fitInsets;
    /// <summary>推迟滚动基准的取证日志是否已输出（每段连续未布局期只记一次）。</summary>
    private bool _deferredGeometryLogged;
    /// <summary>正在执行程序化缩放（ZoomToRect / SetZoomScale 动画）：期间的 DidZoom 不重估跟随对焦。</summary>
    private bool _programmaticZoom;
    private bool _swipeStartedFit;
    private double _wheelTranslation;
    private CGPoint _trackpadLastTranslation;
    private bool _trackpadModifierMode;
    private NSObject? _didBecomeActiveObserver;

    /// <summary>视口变化通知，加载会话据此决定代理尺寸与 Full 升级。</summary>
    public event Action? ViewportChanged;

    /// <summary>适应态横向轻扫请求：-1 上一张、+1 下一张（由宿主走共享命令表）。</summary>
    internal event Action<int>? SwipeRequested;

    /// <summary>离散滚轮事件：向上/向下与原生修饰键掩码（宿主查共享命令表）。</summary>
    internal event Action<bool, ulong>? WheelScrolled;

    /// <summary>带用户修饰键的连续精确滚动：纵向增量、指针在视图坐标中的锚点与原生修饰键掩码；返回是否被处理。</summary>
    internal Func<double, CGPoint, ulong, bool>? PreciseModifierWheelHandler { get; set; }

    /// <summary>共享视口（验收读取缩放/平移状态）。</summary>
    internal PhotoViewport Viewport => _viewport;
    /// <summary>手势滚动容器（交互真源：zoomScale/contentOffset/contentInset）。</summary>
    internal UIScrollView ScrollView => _scroll;
    /// <summary>缩放内容视图（验收核对基准尺寸与 contentSize 口径）。</summary>
    internal UIView ZoomContent => _zoomContent;
    /// <summary>轻扫翻页识别器（验收核对单指与同时识别配置）。</summary>
    internal UIPanGestureRecognizer SwipeRecognizer => _swipe;
    /// <summary>触控板/鼠标滚轮识别器（验收核对只接收离散滚动）。</summary>
    internal UIPanGestureRecognizer WheelRecognizer => _wheel;
    /// <summary>触控板连续滚动识别器（验收核对只接收连续滚动与零触点上限）。</summary>
    internal UIPanGestureRecognizer TrackpadScrollRecognizer => _trackpadScroll;
    /// <summary>双击识别器（验收核对与轻扫/上下文菜单共存）。</summary>
    internal UITapGestureRecognizer DoubleTapRecognizer => _doubleTap;
    /// <summary>程序化缩放动画是否正在播放（验收核对动画过程与减少动态效果跳过）。</summary>
    internal bool IsZoomAnimating => _zoomAnimation != null;
    /// <summary>系统减少动态效果；验收测试缝可注入固定值（IMAGE-04）。</summary>
    internal Func<bool> ReduceMotionProvider { get; set; } = () => UIAccessibility.IsReduceMotionEnabled;
    /// <summary>缩放是否处于适应状态。</summary>
    internal bool IsFit => _viewport.IsFit;
    internal DecodedImage? DisplayedImage => _textureSource;
    /// <summary>已按切图语义应用的加载代际；与 <see cref="PhotoLoadSession.Generation"/> 一致说明宿主认到了这次切图。</summary>
    internal int DisplayedGeneration => _generation;
    internal bool PresentationReady => _textureSource != null && _identity != default && _scrollGeometryValid
        && _renderer.TextureWidth > 0 && Bounds.Width > 0 && Bounds.Height > 0;
    /// <summary>源像素对屏幕物理像素的倍率。</summary>
    internal double PhysicalScale => _viewport.PhysicalScale;
    /// <summary>当前全分辨率细节需求。</summary>
    internal bool NeedsFull => _viewport.NeedsFull;
    /// <summary>显示朝向的逻辑图像宽（像素）。</summary>
    internal double DisplayWidth => _viewport.ImageWidth;
    /// <summary>显示朝向的逻辑图像高（像素）。</summary>
    internal double DisplayHeight => _viewport.ImageHeight;
    /// <summary>图像像素到视图点的当前缩放（点/像素）。</summary>
    internal double PointScale => _viewport.Scale;
    /// <summary>主图适应区四边内边距（逻辑点）：窗口减去栏位与裸按钮后的四边避让。</summary>
    internal UIEdgeInsets FitInsets => _fitInsets;
    /// <summary>主图适应区（视图坐标）：适应态照片放进这个矩形，放大后的平移边界也取它的边缘。</summary>
    internal CGRect FitRect => new(_fitInsets.Left, _fitInsets.Top, (nfloat)_viewport.FitWidth, (nfloat)_viewport.FitHeight);
    /// <summary>按当前视图尺寸与四边内边距直接给出的适应区（空态与首轮布局前同样可用）。</summary>
    internal CGRect FitArea => new(
        (double)_fitInsets.Left,
        (double)_fitInsets.Top,
        Math.Max(0, (double)Bounds.Width - (double)_fitInsets.Left - (double)_fitInsets.Right),
        Math.Max(0, (double)Bounds.Height - (double)_fitInsets.Top - (double)_fitInsets.Bottom));
    /// <summary>导航图长边逻辑点（宽形态 150，手机形态 100）。</summary>
    internal double NavigationLongEdge
    {
        get => _viewport.NavigationLongEdge;
        set => _viewport.NavigationLongEdge = value;
    }
    /// <summary>导航图逻辑点尺寸（按显示朝向比例缩小，不补方形衬边）。</summary>
    internal CGSize NavigationSize
    {
        get
        {
            var (width, height) = _viewport.NavigationSize;
            return new CGSize(width, height);
        }
    }
    /// <summary>导航图内的可见区域（NavigationSize 坐标系，逻辑点）。</summary>
    internal CGRect NavigationViewport
    {
        get
        {
            var (x, y, width, height) = _viewport.NavigationViewport;
            return new CGRect(x, y, width, height);
        }
    }
    /// <summary>内存客户端名称。</summary>
    public string Name => "iOSPhotoView";
    /// <summary>纹理（当前 + 最近七份缓存 + 空纹理池，含 mipmap）的 GPU 字节记账，不含三重缓冲绘制目标。</summary>
    internal long TextureBytes => _renderer.TextureBytes;
    /// <summary>累计 GPU 纹理命中次数，供压测识别回切是否免去重复上传。</summary>
    internal long TextureHitCount => _renderer.CacheHitCount;
    /// <summary>纹理（当前 + 最近七份缓存 + 空纹理池，含 mipmap）与三重缓冲的估算 GPU 字节（绘制目标恒为 RGBA16F）。</summary>
    public long FootprintBytes => _renderer.TextureBytes
        + (long)(_viewport.ViewWidth * _viewport.ViewHeight * _viewport.BackingScale * _viewport.BackingScale * 8 * 3);

    /// <summary>当前照片的归一化对焦点（共享视口 API，供后续对焦定位复用；双击一律以点按位置为锚点）。</summary>
    internal CGPoint? FocusPoint
    {
        get => _viewport.FocusX is { } x && _viewport.FocusY is { } y ? new CGPoint(x, y) : null;
        set
        {
            if (value.HasValue) _viewport.SetFocus((double)value.Value.X, (double)value.Value.Y);
            else _viewport.SetFocus(null, null);
        }
    }

    /// <summary>建立共享 Metal 渲染核心并叠加透明滚动视图作手势与物理驱动。</summary>
    /// <param name="frame">初始 frame。</param>
    public iOSPhotoView(CGRect frame) : base(frame)
    {
        _renderer = new MetalPhotoRenderer(_viewport);
        Layer.AddSublayer(_renderer.Layer);

        BackgroundColor = iOSColors.FromToken(DesignTokens.ColorViewerBackground);
        _scroll.BackgroundColor = UIColor.Clear;
        _scroll.ShowsHorizontalScrollIndicator = false;
        _scroll.ShowsVerticalScrollIndicator = false;
        _scroll.Bounces = true;
        _scroll.BouncesZoom = true;
        _scroll.DecelerationRate = UIScrollView.DecelerationRateNormal;
        _scroll.ContentInsetAdjustmentBehavior = UIScrollViewContentInsetAdjustmentBehavior.Never;
        _scroll.Delegate = new ScrollDelegate(this);
        // 透明的缩放内容视图：UIScrollView 通过它承载 zoomScale（缩放只改变该视图的变换），
        // 照片仍由 Metal 图层按视口变换绘制。基准尺寸在 ResetScrollForImage 里设为适应态显示尺寸。
        _zoomContent.BackgroundColor = UIColor.Clear;
        _zoomContent.UserInteractionEnabled = false;
        _scroll.AddSubview(_zoomContent);
        AddSubview(_scroll);

        _zoomTarget = new DisplayLinkTarget(OnZoomAnimationTick);
        var doubleTap = new UITapGestureRecognizer(OnDoubleTap) { NumberOfTapsRequired = 2 };
        _doubleTap = doubleTap;
        AddGestureRecognizer(doubleTap);

        // INPUT-06：适应态单指横/竖轻扫 = 上一张/下一张（放大态交给滚动视图平移）；最多一指，
        // 从落指点起算总位移（与 Android 同口径），双指捏合起手不误翻页。
        _swipe = new SwipePanGestureRecognizer(OnSwipePan)
        {
            MinimumNumberOfTouches = 1,
            MaximumNumberOfTouches = 1,
            CancelsTouchesInView = false,
            DelaysTouchesBegan = false,
        };
        _swipe.Delegate = new SimultaneousRecognizerDelegate();
        AddGestureRecognizer(_swipe);

        // 离散滚轮（鼠标滚轮）按用户绑定执行命令，与 Mac 的“非精确滚轮走命令表”同口径；
        // 触控板（连续滚动）仍交给滚动视图平移，捏合不受影响。
        _wheel = new UIPanGestureRecognizer(OnWheelPan)
        {
            MinimumNumberOfTouches = 0,
            MaximumNumberOfTouches = 0,
            AllowedScrollTypesMask = UIScrollTypeMask.Discrete,
        };
        AddGestureRecognizer(_wheel);
        // 离散滚轮只走命令表（与 Mac 一致）：滚动视图的触摸平移对该识别器 require-to-fail，
        // 手指拖动时本识别器因 0 触点上限定直接失败，滚动视图照常平移；捏合不受影响。
        _scroll.PanGestureRecognizer.RequireGestureRecognizerToFail(_wheel);
        // 连续触控板滚动（INPUT-03/04/06）：修饰键精确滚动交宿主按绑定执行（连续缩放/步长累积），
        // 无修饰键适应态走双指单次轻扫翻页；放大态无修饰键在 ShouldBegin 返回 false，平移与惯性留给滚动视图。
        _trackpadScroll = new UIPanGestureRecognizer(OnTrackpadScroll)
        {
            MinimumNumberOfTouches = 0,
            MaximumNumberOfTouches = 0,
            AllowedScrollTypesMask = UIScrollTypeMask.Continuous,
            CancelsTouchesInView = false,
            DelaysTouchesBegan = false,
        };
        _trackpadScroll.Delegate = new TrackpadScrollDelegate(this);
        AddGestureRecognizer(_trackpadScroll);
        _scroll.PanGestureRecognizer.RequireGestureRecognizerToFail(_trackpadScroll);
        _didBecomeActiveObserver = UIApplication.Notifications.ObserveDidBecomeActive((_, _) =>
            BeginInvokeOnMainThread(() =>
            {
                SetNeedsLayout();
                LayoutIfNeeded();
                DrawFrame();
            }));
        MemoryGovernor.Register(this);
    }

    /// <summary>同步上传像素并重算视口；null 表示清空照片。</summary>
    /// <param name="image">展示产物（F16 线性 scRGB 或 8 位 Display P3），所有权仍在调用方。</param>
    /// <param name="generation">该产物的加载代际（<see cref="PhotoLoadSession.Generation"/>）；代际变化即切图。</param>
    /// <remarks>
    /// 切图判定同时看代际与身份：STATE-01 的缓存命中切图不经过空图，同机型连拍的照片身份完全相同，
    /// 只比身份会把它误判成代理↔Full 热替换，丢掉 IMAGE-02 的跟随对焦居中；
    /// 代际相同而身份变化是 IMAGE-01 的元数据纠正（Full 纠正源尺寸），仍按切图语义处理。
    /// </remarks>
    public void SetImage(DecodedImage? image, int generation)
    {
        _trackpadSwipe.Cancel();
        bool newGeneration = generation != _generation;
        _generation = generation;
        if (image == null)
        {
            CancelZoomAnimation();
            _identity = default;
            _textureSource = null;
            _renderer.SetTexture(null);
            _viewport.ClearTexture();
            DrawFrame();
            ViewportChanged?.Invoke();
            return;
        }
        var identity = (image.SourceWidth, image.SourceHeight, image.Orientation);
        bool sameTexture = ReferenceEquals(image, _textureSource);
        if (sameTexture && !newGeneration)
        {
            // 会话只是状态通知（如"增强计算中"提示）：同一份产物已在纹理里，重绘即可。
            DrawFrame();
            return;
        }
        // STATE-01：缓存命中切图不经过空图，重新选中命中同一缓存实例时也不得当作热替换——不重传纹理但按切图语义重定位。
        if (!sameTexture)
        {
            _renderer.SetTexture(image);
            _textureSource = image;
        }
        if (!newGeneration && identity == _identity)
        {
            // 同一张照片的代理 ↔ Full 热替换：几何基准恒定（ImageSize 不变），只换纹理；
            // 滚动状态与视口缩放/平移一律不动，避免"增强/升 Full 时照片被拽走"。
            _viewport.ApplyTexture(_renderer.TextureWidth);
            DrawFrame();
            ViewportChanged?.Invoke();
            return;
        }
        CancelZoomAnimation();
        _identity = identity;
        // 新照片沿用共享视口 ApplyImage 的切图语义：适应态重新适应；
        // 对焦跟随开启时保持缩放倍率并居中到新照片对焦点；否则保持缩放倍率与同一归一化中心点。
        // 几何基准始终取全分辨率逻辑尺寸（SourceWidth/Height），与代理纹理尺寸无关。
        _viewport.BeginImageChange();
        _viewport.ApplyImage(image.SourceWidth, image.SourceHeight, image.Orientation, _renderer.TextureWidth);
        SyncScrollFromViewport(animated: false);
        DrawFrame();
        ViewportChanged?.Invoke();
    }

    /// <summary>适应视口，保持照片比例并在物理像素超采样代理上绘制。</summary>
    public void FitToView()
    {
        if (_identity == default) return;
        _trackpadSwipe.Cancel();
        CancelZoomAnimation();
        _viewport.FitToView();
        SyncScrollFromViewport(animated: false);
    }

    /// <summary>
    /// 设置主图适应区四边内边距（窗口减去栏位与裸按钮后的避让）：滚动视图仍铺满 Bounds，
    /// 内边距只进入 <c>contentInset</c> 与共享视口。值不变时什么都不做；变化后沿用布局/旋转的重建路径——
    /// 适应态重新适应到新适应区，放大态保持适应区中心下的图像点与相对缩放。
    /// 尺寸与内边距同时变化（旋转、分屏、舞台限宽）时一次性落地：先按旧几何读出缩放与中心，
    /// 再同步新尺寸与新内边距后重建，避免用新尺寸配旧避让算出负适应区而把视口中心钳掉。
    /// </summary>
    /// <param name="insets">四边内边距（逻辑点，负值按 0）。</param>
    internal void SetFitInsets(UIEdgeInsets insets)
    {
        var normalized = new UIEdgeInsets(
            (nfloat)Math.Max(0, (double)insets.Top),
            (nfloat)Math.Max(0, (double)insets.Left),
            (nfloat)Math.Max(0, (double)insets.Bottom),
            (nfloat)Math.Max(0, (double)insets.Right));
        if (normalized.Equals(_fitInsets)) return;
        CancelZoomAnimation();
        bool sizePending = Math.Abs(_viewport.ViewWidth - (double)Bounds.Width) > .5
            || Math.Abs(_viewport.ViewHeight - (double)Bounds.Height) > .5;
        // 相对缩放与中心图像点必须先按旧适应区读出，再写新内边距（写完后视口中心语义就换了基准）。
        double relativeZoom = _scrollGeometryValid
            ? Math.Max(1, (double)_scroll.ZoomScale)
            : (_viewport.IsFit ? 1 : Math.Max(1, _viewport.Scale / Math.Max(1e-9, _viewport.FitScale)));
        var center = _viewport.CenterUV;
        _fitInsets = normalized;
        _viewport.SetFitInsets(new EdgeInsets(
            (double)normalized.Left, (double)normalized.Top, (double)normalized.Right, (double)normalized.Bottom));
        if (sizePending)
        {
            double width = (double)Bounds.Width, height = (double)Bounds.Height;
            _viewport.ResizeView(width, height, DisplayScale);
            if (_identity == default || width < 1 || height < 1)
            {
                _scrollGeometryValid = false;
                DrawFrame();
                ViewportChanged?.Invoke();
                return;
            }
        }
        else if (_identity == default || (double)Bounds.Width < 1 || (double)Bounds.Height < 1)
        {
            // 尚未上屏或尺寸为零：由下一次布局按新内边距重建基准。
            _scrollGeometryValid = false;
            DrawFrame();
            ViewportChanged?.Invoke();
            return;
        }
        if (_viewport.IsFit)
        {
            _viewport.FitToView();
            relativeZoom = 1;
            center = (.5, .5);
        }
        RebuildScrollGeometry(relativeZoom, center);
        DrawFrame();
        ViewportChanged?.Invoke();
    }

    /// <summary>
    /// 适应 ↔ 物理 100% 切换（控制栏 Fit 命令与热键）：
    /// 适应态且照片有对焦点时以对焦点为中心放大到 100% 并开启跟随对焦，无对焦点时从视口中心放大；
    /// 已放大时回适应。视图状态一律经共享视口决定，再逐帧同步到滚动视图与 Metal 层（与双击同一路径）。
    /// </summary>
    internal void ToggleFit()
    {
        if (_identity == default) return;
        _trackpadSwipe.Cancel();
        AnimateViewport(() => _viewport.ToggleFit(null));
    }

    /// <summary>跳到预设物理倍率（验收与预设缩放命令共用；锚点为视口中心）。</summary>
    /// <param name="scale">目标物理倍率（1 = 源像素对屏幕物理像素 1:1）。</param>
    public void ZoomToPhysical(double scale)
    {
        if (_identity == default) return;
        _trackpadSwipe.Cancel();
        AnimateViewport(() => _viewport.ZoomToPhysical(scale));
    }

    /// <summary>按比例放大或缩小，锚定视口中心（共享命令表的比例缩放命令）。</summary>
    /// <param name="factor">倍率因子（&gt;1 放大）。</param>
    public void ZoomBy(double factor)
    {
        if (_identity == default) return;
        AnimateViewport(() => _viewport.ZoomBy(factor, null));
    }

    /// <summary>
    /// 修饰键精确滚动连续缩放（INPUT-04）：无动画、锚定指针实时缩放，并按 IMAGE-04@ios 夹回适应态下限。
    /// </summary>
    /// <param name="factor">倍率因子（&gt;1 放大）。</param>
    /// <param name="anchor">指针在视图坐标中的锚点（逻辑点）。</param>
    internal void ZoomByImmediate(double factor, CGPoint anchor)
    {
        if (_identity == default) return;
        CancelZoomAnimation();
        if (_scroll.Decelerating)
        {
            _syncingScroll = true;
            try { _scroll.SetContentOffset(_scroll.ContentOffset, false); }
            finally { _syncingScroll = false; }
            PullViewportFromScroll(interactive: false);
        }
        _viewport.ZoomBy(factor, ((double)anchor.X, (double)anchor.Y));
        // IMAGE-04@ios：触屏最小缩放为适应态，小图/RAW 预览停回适应态，不缩到比适应更小。
        if (!_viewport.IsFit && _viewport.Scale < _viewport.FitScale - 1e-9) _viewport.FitToView();
        ApplyScrollState(_viewport.Scale, _viewport.PanX, _viewport.PanY, _viewport.IsFit);
    }

    /// <summary>按物理倍率缩放并把显示朝向的归一化点移到视口中心（分析栏细节预览双击用）。</summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    /// <param name="physicalScale">目标物理倍率（1 = 源像素对屏幕物理像素 1:1）。</param>
    public void FocusOnPoint(double u, double v, double physicalScale)
    {
        if (_identity == default) return;
        _trackpadSwipe.Cancel();
        AnimateViewport(() => _viewport.FocusOnPoint(u, v, physicalScale));
    }

    /// <summary>把显示朝向的归一化图像点移到视口中心（适应区中心，导航图拖动/点按用），滚动视图仍执行实际位移。</summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    internal void CenterOnNormalizedPoint(double u, double v)
    {
        if (_identity == default) return;
        CancelZoomAnimation();
        // 用户导航（点按/拖动导航图）：后续 Scrolled 属于交互口径，按 5% UV 重估跟随对焦。
        _programmaticZoom = false;
        double zoom = Math.Max(1, (double)_scroll.ZoomScale);
        var display = FitContentSize();
        var insets = CenteringInsets(zoom, display);
        double width = (double)Bounds.Width, height = (double)Bounds.Height;
        var fitCenter = FitCenter;
        var offset = new CGPoint(
            Math.Clamp(u * (double)display.Width * zoom - fitCenter.X, -(double)insets.Left, Math.Max(-(double)insets.Left, (double)display.Width * zoom - width + (double)insets.Right)),
            Math.Clamp(v * (double)display.Height * zoom - fitCenter.Y, -(double)insets.Top, Math.Max(-(double)insets.Top, (double)display.Height * zoom - height + (double)insets.Bottom)));
        _scroll.SetContentOffset(offset, false);
    }

    /// <summary>
    /// 双击落点（识别器与验收共用）：走共享 <see cref="PhotoViewport.ToggleFit"/>——适应态以触点为中心放大到物理 100%，
    /// 放大态回适应。
    /// </summary>
    /// <param name="point">主图视图坐标（点）。</param>
    internal void DoubleTapAt(CGPoint point)
    {
        if (_identity == default) return;
        AnimateViewport(() => _viewport.ToggleFit(((double)point.X, (double)point.Y)));
    }

    /// <summary>显示朝向的归一化点 → 主图视图坐标（分析栏绿框定位用）。</summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    /// <returns>视图坐标。</returns>
    internal CGPoint ViewPoint(double u, double v)
    {
        var (x, y) = _viewport.ViewPoint(u, v);
        return new CGPoint(x, y);
    }

    /// <summary>宿主布局变化：刷新物理尺寸并按"同一图像点留在视口中心、同一相对缩放"重建滚动基准。</summary>
    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        _renderer.Layer.Frame = Layer.Bounds;
        _scroll.Frame = Bounds;
        double width = (double)Bounds.Width, height = (double)Bounds.Height;
        _renderer.ResizeDrawable(width, height, DisplayScale);
        if (_identity == default || width < 1 || height < 1)
        {
            CancelZoomAnimation();
            // 尚未成形（被移出视图树、尺寸归零）时只同步尺寸，不重建滚动基准；下一次有效布局会重建。
            _viewport.ResizeView(width, height, DisplayScale);
            DrawFrame();
            return;
        }
        bool sizeChanged = Math.Abs(_viewport.ViewWidth - width) > .5 || Math.Abs(_viewport.ViewHeight - height) > .5
            || Math.Abs(_viewport.BackingScale - DisplayScale) > 1e-6;
        if (!sizeChanged)
        {
            // 尺寸未变但滚动基准尚未建立（首图在视图完成布局前上屏、或上屏时尺寸为零）：
            // 必须在这里补建，否则滚动视图停在 contentSize=0 / MaximumZoomScale=1，双击与捏合都不生效。
            if (!_scrollGeometryValid) SyncScrollFromViewport(animated: false);
            DrawFrame();
            return;
        }
        CancelZoomAnimation();
        // 先按"旧几何"记录相对缩放与中心图像点：接下来改滚动视图 frame 会让 UIKit 立刻约束偏移，
        // 从滚动状态反算就会读到新旧尺寸混在一起的状态。
        double relativeZoom = _scrollGeometryValid
            ? Math.Max(1, (double)_scroll.ZoomScale)
            : (_viewport.IsFit ? 1 : _viewport.Scale / Math.Max(1e-9, _viewport.FitScale));
        var center = _scrollGeometryValid ? ViewportCenterImagePoint() : _viewport.CenterUV;
        _viewport.ResizeView(width, height, DisplayScale);
        RebuildScrollGeometry(relativeZoom, center);
        DrawFrame();
        ViewportChanged?.Invoke();
    }

    /// <summary>生成单帧照片；变换与 EXIF 方向都由顶点阶段处理，缩小时使用三线性 mipmap。</summary>
    public void DrawFrame()
    {
        if ((double)Bounds.Width < 1 || (double)Bounds.Height < 1) return;
        _renderer.DrawFrame();
    }

    /// <summary>读取真实 GPU 照片帧，供自动验收；navigation=true 时输出导航图尺寸的等比小图。</summary>
    /// <param name="navigation">是否输出导航图尺寸的等比小图。</param>
    /// <returns>线性 RGBA16F 帧，缓冲由池化租约持有。</returns>
    public DecodedImage CaptureLinearFrame(bool navigation = false) => _renderer.CaptureLinearFrame(navigation);

    /// <summary>压力响应：只置待处理标记，实际修剪派到主线程，探测线程不释放 GPU 资源。</summary>
    public void Trim(PressureLevel level)
    {
        _renderer.RequestTrim(level);
        BeginInvokeOnMainThread(_renderer.ApplyPendingTrim);
    }

    /// <summary>释放 Metal 资源并注销内存客户端。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelZoomAnimation();
            if (_didBecomeActiveObserver != null) NSNotificationCenter.DefaultCenter.RemoveObserver(_didBecomeActiveObserver);
            _didBecomeActiveObserver = null;
            MemoryGovernor.Unregister(this);
            _renderer.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>屏幕物理倍率；未知时按 1 处理，LayoutSubviews 会随后刷新。</summary>
    private double DisplayScale
    {
        get
        {
            double scale = TraitCollection.DisplayScale;
            return scale > 0 ? scale : 1;
        }
    }

    /// <summary>适应区中心（视图坐标）：程序化缩放与"视口中心"语义一律以它为准。</summary>
    private (double X, double Y) FitCenter
    {
        get
        {
            var fit = FitRect;
            return ((double)fit.X + (double)fit.Width / 2, (double)fit.Y + (double)fit.Height / 2);
        }
    }

    /// <summary>zoomScale=1 时的内容尺寸，即适应态显示尺寸。</summary>
    private CGSize FitContentSize()
        => new(_viewport.ImageWidth * _viewport.FitScale, _viewport.ImageHeight * _viewport.FitScale);

    /// <summary>允许的最大 zoomScale：物理 16 倍封顶，且不得小于 1（否则 UIKit 拒绝缩放）。</summary>
    private double MaximumZoomScale()
        => Math.Max(1, MaximumPhysicalScale / Math.Max(1e-6, _viewport.BackingScale) / Math.Max(1e-6, _viewport.FitScale));

    /// <summary>
    /// 单指轻扫判定入口（识别器与验收共用，INPUT-06）：只有适应态、横/竖主轴位移达到统一阈值且占优，
    /// 且末速度未明显反向折返时才翻页；放大态的滑动保持平移语义，不产生翻页。
    /// </summary>
    /// <param name="dx">水平总位移（点，右正，从落指点起算）。</param>
    /// <param name="dy">纵向总位移（点，下正，从落指点起算）。</param>
    /// <param name="velocityX">水平速度（点/秒，右正）。</param>
    /// <param name="velocityY">纵向速度（点/秒，下正）。</param>
    /// <returns>是否发起了翻页请求。</returns>
    internal bool ApplySwipe(double dx, double dy, double velocityX, double velocityY = 0)
    {
        if (!_viewport.IsFit) return false;
        int direction = PhotoSwipeGesture.Evaluate(dx, dy, velocityX, velocityY);
        if (direction == 0) return false;
        SwipeRequested?.Invoke(direction);
        return true;
    }

    /// <summary>
    /// 触控板轻扫验收入口（复用完整 Begin → Feed → End 流程）：适应态按共享口径触发一次翻页，
    /// 放大态与反向折返不触发。
    /// </summary>
    /// <param name="dx">水平总位移（点，右正）。</param>
    /// <param name="dy">纵向总位移（点，下正）。</param>
    /// <param name="vx">水平末速度（点/秒，右正）。</param>
    /// <param name="vy">纵向末速度（点/秒，下正）。</param>
    /// <returns>翻页方向：-1 上一张、+1 下一张、0 不触发。</returns>
    internal int ApplyTrackpadSwipeForChecks(double dx, double dy, double vx, double vy)
    {
        _trackpadSwipe.Cancel();
        _trackpadSwipe.Begin(_viewport.IsFit);
        _trackpadSwipe.Feed(dx, dy);
        return ApplyTrackpadSwipeEnd(dx, dy, vx, vy);
    }

    /// <summary>轻扫识别器：起手记录是否处于适应态，抬手时按落指点总位移与共享口径判定。</summary>
    /// <param name="recognizer">轻扫识别器。</param>
    private void OnSwipePan(UIPanGestureRecognizer recognizer)
    {
        if (recognizer.State == UIGestureRecognizerState.Began)
        {
            _swipeStartedFit = _viewport.IsFit && !_swipe.SawMultiTouch;
            return;
        }
        if (recognizer.State != UIGestureRecognizerState.Ended || !_swipeStartedFit || _swipe.SawMultiTouch) return;
        var translation = _swipe.TotalTranslation(this);
        var velocity = recognizer.VelocityInView(this);
        ApplySwipe((double)translation.X, (double)translation.Y, (double)velocity.X, (double)velocity.Y);
    }

    /// <summary>
    /// 离散滚轮：按增量方向交共享手势映射（含修饰键与苹果键盘映射），再查用户绑定；
    /// 与 Mac 一致，没绑定任何命令时滚轮留在照片上无动作。
    /// </summary>
    /// <param name="recognizer">滚轮识别器。</param>
    private void OnWheelPan(UIPanGestureRecognizer recognizer)
    {
        if (recognizer.State is UIGestureRecognizerState.Began or UIGestureRecognizerState.Changed)
        {
            var translation = recognizer.TranslationInView(this);
            double delta = (double)translation.Y - _wheelTranslation;
            _wheelTranslation = (double)translation.Y;
            if (Math.Abs(delta) < 1) return;
            WheelScrolled?.Invoke(delta > 0, (ulong)recognizer.ModifierFlags);
            return;
        }
        if (recognizer.State is UIGestureRecognizerState.Ended or UIGestureRecognizerState.Cancelled or UIGestureRecognizerState.Failed)
            _wheelTranslation = 0;
    }

    /// <summary>
    /// 触控板连续滚动（INPUT-03/04/06）：带修饰键时把精确滚动增量交宿主（连续锚点缩放或步长累积），
    /// 无修饰键且处于适应态时按双指单次轻扫翻页（一次手势至多一张，忽略惯性，反向折返取消）。
    /// </summary>
    /// <param name="recognizer">触控板连续滚动识别器。</param>
    private void OnTrackpadScroll(UIPanGestureRecognizer recognizer)
    {
        const UIKeyModifierFlags UserModifiers = UIKeyModifierFlags.Command | UIKeyModifierFlags.Control
            | UIKeyModifierFlags.Alternate | UIKeyModifierFlags.Shift;
        if (recognizer.State == UIGestureRecognizerState.Began)
        {
            _trackpadLastTranslation = CGPoint.Empty;
            _trackpadModifierMode = (recognizer.ModifierFlags & UserModifiers) != 0;
            if (!_trackpadModifierMode) _trackpadSwipe.Begin(_viewport.IsFit);
            else _trackpadSwipe.Cancel();
            return;
        }
        if (recognizer.State == UIGestureRecognizerState.Changed)
        {
            var translation = recognizer.TranslationInView(this);
            double dx = (double)translation.X - (double)_trackpadLastTranslation.X;
            double dy = (double)translation.Y - (double)_trackpadLastTranslation.Y;
            _trackpadLastTranslation = translation;
            if (_trackpadModifierMode)
            {
                if (Math.Abs(dy) >= 0.01)
                    PreciseModifierWheelHandler?.Invoke(dy, recognizer.LocationInView(this), (ulong)recognizer.ModifierFlags);
            }
            else
            {
                _trackpadSwipe.Feed(dx, dy);
            }
            return;
        }
        if (recognizer.State == UIGestureRecognizerState.Ended)
        {
            if (!_trackpadModifierMode)
            {
                var translation = recognizer.TranslationInView(this);
                var velocity = recognizer.VelocityInView(this);
                _ = ApplyTrackpadSwipeEnd((double)translation.X, (double)translation.Y,
                    (double)velocity.X, (double)velocity.Y);
            }
            _trackpadLastTranslation = CGPoint.Empty;
            _trackpadModifierMode = false;
            return;
        }
        if (recognizer.State is UIGestureRecognizerState.Cancelled or UIGestureRecognizerState.Failed)
        {
            _trackpadSwipe.Cancel();
            _trackpadLastTranslation = CGPoint.Empty;
            _trackpadModifierMode = false;
        }
    }

    /// <summary>结束一次触控板轻扫会话，按共享口径与末速度反向折返取消后派发一次翻页请求。</summary>
    /// <param name="dx">水平总位移（点，右正）。</param>
    /// <param name="dy">纵向总位移（点，下正）。</param>
    /// <param name="vx">水平末速度（点/秒，右正）。</param>
    /// <param name="vy">纵向末速度（点/秒，下正）。</param>
    /// <returns>翻页方向：-1 上一张、+1 下一张、0 不触发。</returns>
    private int ApplyTrackpadSwipeEnd(double dx, double dy, double vx, double vy)
    {
        int direction = _trackpadSwipe.End(isStillFit: _viewport.IsFit);
        if (direction == 0) return 0;
        bool horizontal = Math.Abs(dx) >= Math.Abs(dy);
        double displacement = horizontal ? dx : dy;
        double velocity = horizontal ? vx : vy;
        if (Math.Abs(velocity) >= PhotoSwipeGesture.ReversalVelocityThreshold
            && Math.Sign(velocity) != Math.Sign(displacement))
            return 0;
        SwipeRequested?.Invoke(direction);
        return direction;
    }

    /// <summary>双击识别器入口。</summary>
    /// <param name="recognizer">双击识别器。</param>
    private void OnDoubleTap(UITapGestureRecognizer recognizer) => DoubleTapAt(recognizer.LocationInView(this));

    /// <summary>用户开始拖动或捏合：立即中止程序化缩放动画，停在当前帧交由手势接管（IMAGE-05）。</summary>
    private void OnUserGestureStarted()
    {
        if (_syncingScroll) return;
        CancelZoomAnimation();
        _programmaticZoom = false;
    }

    /// <summary>缩放结束：清除程序化标记，动画最终帧之后按非交互口径再同步一次（不重估跟随对焦）。</summary>
    private void OnZoomingEnded()
    {
        _programmaticZoom = false;
        if (_syncingScroll) return;
        UpdateCenteringInsets();
        PullViewportFromScroll(interactive: false);
    }

    /// <summary>滚动视图缩放回调：先按新倍率重算居中内边距（它会影响 contentOffset），再从滚动状态派生视口。</summary>
    /// <param name="scrollView">发送事件的滚动视图。</param>
    private void OnDidZoom(UIScrollView scrollView)
    {
        if (_syncingScroll) return;
        UpdateCenteringInsets();
        PullViewportFromScroll(interactive: !_programmaticZoom);
    }

    /// <summary>滚动视图位移（拖动、惯性、回弹）后同步视口并重绘。</summary>
    /// <param name="scrollView">发送事件的滚动视图。</param>
    private void OnScrolled(UIScrollView scrollView)
    {
        if (_syncingScroll) return;
        // 用户拖动/惯性滚动会接管缩放动画（例如动画途中被拖住），此后按交互口径重估跟随对焦。
        if (scrollView.Dragging || scrollView.Decelerating) _programmaticZoom = false;
        PullViewportFromScroll(interactive: !_programmaticZoom);
    }

    /// <summary>
    /// 从滚动状态（zoomScale / contentOffset）派生视口缩放与平移并重绘。
    /// 内容尺寸 = 适应态显示尺寸，故缩放 = 适应缩放 × zoomScale；照片中心相对视口中心的偏移由可见内容原点反算。
    /// 捏合过程中视口会被共享数学钳制（照片不跟着回弹位移），回弹结束后偏移回到合法范围，两边自然一致。
    /// </summary>
    /// <param name="interactive">是否来自用户手势；程序化缩放/切图重建只同步状态，不重估跟随对焦。</param>
    private void PullViewportFromScroll(bool interactive = true)
    {
        if (_syncingScroll || _identity == default) return;
        if ((double)Bounds.Width < 1 || (double)Bounds.Height < 1) return;
        double zoom = Math.Max(ZoomEpsilon, (double)_scroll.ZoomScale);
        double scale = _viewport.FitScale * zoom;
        double displayedWidth = _viewport.ImageWidth * scale;
        double displayedHeight = _viewport.ImageHeight * scale;
        double panX = displayedWidth / 2 - (double)_scroll.ContentOffset.X - (double)Bounds.Width / 2;
        double panY = displayedHeight / 2 - (double)_scroll.ContentOffset.Y - (double)Bounds.Height / 2;
        double previousScale = _viewport.Scale, previousX = _viewport.PanX, previousY = _viewport.PanY;
        _viewport.ApplyGestureView(scale, panX, panY, interactive);
        DrawFrame();
        if (Math.Abs(previousScale - _viewport.Scale) > 1e-9
            || Math.Abs(previousX - _viewport.PanX) > 1e-6
            || Math.Abs(previousY - _viewport.PanY) > 1e-6)
            ViewportChanged?.Invoke();
    }

    /// <summary>
    /// 播放程序化缩放动画（IMAGE-02/04/05）：先由共享视口算出终值，再以 <see cref="CADisplayLink"/>
    /// 按 <c>motion.image.zoom.duration</c> 与三次缓出逐帧同步 <see cref="UIScrollView"/> 与 Metal 画面；
    /// 系统开启减少动态效果时直接落到终点，用户触摸/捏合/切图立即停在当前帧。
    /// </summary>
    /// <param name="mutate">直接改写共享视口目标状态的动作。</param>
    private void AnimateViewport(Action mutate)
    {
        if (_identity == default) return;
        CancelZoomAnimation();
        if ((double)Bounds.Width < 1 || (double)Bounds.Height < 1 || !_scrollGeometryValid)
        {
            mutate();
            SyncScrollFromViewport(animated: false);
            return;
        }
        if (_scroll.Decelerating)
        {
            _syncingScroll = true;
            try { _scroll.SetContentOffset(_scroll.ContentOffset, false); }
            finally { _syncingScroll = false; }
            PullViewportFromScroll(interactive: false);
        }
        double startScale = _viewport.Scale, startPanX = _viewport.PanX, startPanY = _viewport.PanY;
        mutate();
        // IMAGE-04@ios：触屏最小缩放为适应态，小图/RAW 预览停回适应态，不缩到比适应更小。
        if (!_viewport.IsFit && _viewport.Scale < _viewport.FitScale - 1e-9) _viewport.FitToView();
        double endScale = _viewport.Scale, endPanX = _viewport.PanX, endPanY = _viewport.PanY;
        bool endFit = _viewport.IsFit;
        if (Math.Abs(endScale - startScale) < 1e-6
            && Math.Abs(endPanX - startPanX) < 1e-4
            && Math.Abs(endPanY - startPanY) < 1e-4)
        {
            ApplyScrollState(endScale, endPanX, endPanY, endFit);
            return;
        }
        if (ReduceMotionProvider())
        {
            ApplyScrollState(endScale, endPanX, endPanY, endFit);
            return;
        }
        // 退回起点准备逐帧插值；interactive: false 保留 mutate 刚决定的 FollowsFocus。
        _viewport.ApplyGestureView(startScale, startPanX, startPanY, interactive: false);
        _zoomStartScale = startScale;
        _zoomStartPanX = startPanX;
        _zoomStartPanY = startPanY;
        _zoomEndScale = endScale;
        _zoomEndPanX = endPanX;
        _zoomEndPanY = endPanY;
        _zoomEndFit = endFit;
        _zoomStartTime = CAAnimation.CurrentMediaTime();
        _programmaticZoom = true;
        _zoomAnimation = CADisplayLink.Create(_zoomTarget, new Selector("handleZoomDisplayLink:"));
        _zoomAnimation.AddToRunLoop(NSRunLoop.Main, NSRunLoopMode.Common);
    }

    /// <summary>程序化缩放动画每帧回调：插值缩放与平移，并保持 UIScrollView 与 Metal 同帧一致。</summary>
    private void OnZoomAnimationTick()
    {
        if (_zoomAnimation == null || _identity == default)
        {
            CancelZoomAnimation();
            return;
        }
        double elapsedMs = (CAAnimation.CurrentMediaTime() - _zoomStartTime) * 1000.0;
        double progress = Math.Clamp(elapsedMs / DesignTokens.MotionImageZoomDuration, 0, 1);
        if (progress >= 1)
        {
            CancelZoomAnimation();
            ApplyScrollState(_zoomEndScale, _zoomEndPanX, _zoomEndPanY, _zoomEndFit);
            return;
        }
        double eased = FilmstripAnimation.EaseOutCubic(progress);
        double scale = _zoomStartScale + (_zoomEndScale - _zoomStartScale) * eased;
        double panX = _zoomStartPanX + (_zoomEndPanX - _zoomStartPanX) * eased;
        double panY = _zoomStartPanY + (_zoomEndPanY - _zoomStartPanY) * eased;
        ApplyScrollState(scale, panX, panY, isFit: false);
    }

    /// <summary>中止进行中的程序化缩放动画，保持当前帧位置与倍率不变。</summary>
    private void CancelZoomAnimation()
    {
        if (_zoomAnimation == null) return;
        _zoomAnimation.Invalidate();
        _zoomAnimation.Dispose();
        _zoomAnimation = null;
        _programmaticZoom = false;
    }

    /// <summary>
    /// 将指定缩放与平移同步写入 <see cref="UIScrollView"/>（非动画，避免 CAAnimation 互相取消），
    /// 再由滚动状态反算视口并提交 Metal 单帧绘制，保证滚动真源与屏幕画面同帧一致。
    /// </summary>
    private void ApplyScrollState(double scale, double panX, double panY, bool isFit)
    {
        if (_identity == default || (double)Bounds.Width < 1 || (double)Bounds.Height < 1) return;
        double fitScale = Math.Max(1e-9, _viewport.FitScale);
        double zoom = isFit ? 1 : Math.Clamp(scale / fitScale, 1, (double)_scroll.MaximumZoomScale);
        var display = FitContentSize();
        var insets = CenteringInsets(zoom, display);
        double width = (double)Bounds.Width, height = (double)Bounds.Height;
        double displayedWidth = (double)display.Width * zoom;
        double displayedHeight = (double)display.Height * zoom;
        double offsetX = Math.Clamp(displayedWidth / 2 - width / 2 - panX,
            -(double)insets.Left, Math.Max(-(double)insets.Left, displayedWidth - width + (double)insets.Right));
        double offsetY = Math.Clamp(displayedHeight / 2 - height / 2 - panY,
            -(double)insets.Top, Math.Max(-(double)insets.Top, displayedHeight - height + (double)insets.Bottom));
        _syncingScroll = true;
        try
        {
            _scroll.SetZoomScale((nfloat)zoom, false);
            if (_scroll.ContentInset != insets) _scroll.ContentInset = insets;
            _scroll.ContentOffset = new CGPoint(offsetX, offsetY);
        }
        finally
        {
            _syncingScroll = false;
        }
        if (isFit)
        {
            _viewport.FitToView();
        }
        else
        {
            double actualScale = fitScale * Math.Max(ZoomEpsilon, (double)_scroll.ZoomScale);
            double actualWidth = _viewport.ImageWidth * actualScale;
            double actualHeight = _viewport.ImageHeight * actualScale;
            double actualPanX = actualWidth / 2 - (double)_scroll.ContentOffset.X - width / 2;
            double actualPanY = actualHeight / 2 - (double)_scroll.ContentOffset.Y - height / 2;
            _viewport.ApplyGestureView(actualScale, actualPanX, actualPanY, interactive: false);
        }
        DrawFrame();
        ViewportChanged?.Invoke();
    }

    /// <summary>
    /// 用共享视口当前状态重建滚动视图基准（非动画路径，用于切图与布局建立基准）：
    /// 适应态 → zoomScale 1；放大态 → 相对适应缩放 = 视口缩放 / 适应缩放，锚点为视口中心的归一化图像点。
    /// 尺寸尚未成形时标记基准无效，由下一次 <see cref="LayoutSubviews"/> 补建，绝不留下未初始化的滚动状态。
    /// 由视口意图驱动的变化必须显式通知：滚动视图随后派生出的视口可能与目标一致（Pull 判定"无变化"），
    /// 不通知就会漏掉导航指示器刷新与 Full 升级（例如 Fit 之后 NeedsFull 由 true 变 false）。
    /// </summary>
    /// <param name="animated">保留参数以区分调用语义；切图/布局统一传 false 立即到位。</param>
    private void SyncScrollFromViewport(bool animated)
    {
        if (_identity == default)
        {
            _scrollGeometryValid = false;
            return;
        }
        if ((double)Bounds.Width < 1 || (double)Bounds.Height < 1)
        {
            // 首图早于视图布局上屏：此刻写不出 contentSize/缩放范围，推迟到下一次 LayoutSubviews 补建。
            if (!_deferredGeometryLogged)
            {
                _deferredGeometryLogged = true;
                Logger.LogDebug("照片上屏时视口尚未布局（{Width:0}×{Height:0}），滚动基准推迟到下一次布局", Bounds.Width, Bounds.Height);
            }
            _scrollGeometryValid = false;
            return;
        }
        _deferredGeometryLogged = false;
        // IMAGE-04@ios：滚动视图最小缩放是适应态（zoomScale 1），物理 100% 不高于适应倍率的素材停回适应态。
        if (!_viewport.IsFit && _viewport.Scale < _viewport.FitScale - 1e-9) _viewport.FitToView();
        double relativeZoom = _viewport.IsFit ? 1 : _viewport.Scale / Math.Max(1e-9, _viewport.FitScale);
        RebuildScrollGeometry(relativeZoom, _viewport.CenterUV);
        DrawFrame();
        ViewportChanged?.Invoke();
    }

    /// <summary>布局尺寸/屏幕倍率变化：以"同一图像点留在视口中心 + 同一相对缩放"重建滚动基准。</summary>
    /// <param name="relativeZoom">变化前的 zoomScale（相对适应态）。</param>
    /// <param name="center">变化前视口中心对应的归一化图像点。</param>
    private void RebuildScrollGeometry(double relativeZoom, (double U, double V) center)
    {
        _syncingScroll = true;
        try
        {
            _scroll.SetZoomScale(1, false);
            var display = FitContentSize();
            _zoomContent.Frame = new CGRect(CGPoint.Empty, display);
            _scroll.ContentSize = display;
            _scroll.MinimumZoomScale = 1;
            _scroll.MaximumZoomScale = (nfloat)MaximumZoomScale();
            double zoom = Math.Clamp(relativeZoom, 1, (double)_scroll.MaximumZoomScale);
            _scroll.SetZoomScale((nfloat)zoom, false);
            var insets = CenteringInsets(zoom, display);
            _scroll.ContentInset = insets;
            double width = (double)Bounds.Width, height = (double)Bounds.Height;
            var fitCenter = FitCenter;
            _scroll.ContentOffset = new CGPoint(
                Math.Clamp(center.U * (double)display.Width * zoom - fitCenter.X, -(double)insets.Left, Math.Max(-(double)insets.Left, (double)display.Width * zoom - width + (double)insets.Right)),
                Math.Clamp(center.V * (double)display.Height * zoom - fitCenter.Y, -(double)insets.Top, Math.Max(-(double)insets.Top, (double)display.Height * zoom - height + (double)insets.Bottom)));
        }
        finally
        {
            _syncingScroll = false;
        }
        _scrollGeometryValid = true;
        PullViewportFromScroll(interactive: false);
    }

    /// <summary>
    /// 居中内边距：适应区内边距 + 内容在某一轴上小于适应区时的居中补偿（UIScrollView 的标准居中模式）。
    /// 缩放跨过适应区尺寸时补偿连续趋近 0，不产生内容跳动；捏合回调与每次滚动状态重建都更新。
    /// </summary>
    private void UpdateCenteringInsets()
    {
        var insets = CenteringInsets(Math.Max(1, (double)_scroll.ZoomScale), FitContentSize());
        if (_scroll.ContentInset != insets) _scroll.ContentInset = insets;
    }

    /// <summary>按给定缩放倍率与适应态内容尺寸计算内边距：四边避让 + 适应区内的居中补偿。</summary>
    /// <param name="zoom">相对适应态的缩放倍率。</param>
    /// <param name="display">适应态（zoomScale=1）内容尺寸。</param>
    /// <returns>四边内边距：内侧为适应区避让，外侧为居中补偿。</returns>
    private UIEdgeInsets CenteringInsets(double zoom, CGSize display)
    {
        var fit = FitRect;
        double horizontal = Math.Max(0, ((double)fit.Width - (double)display.Width * zoom) / 2);
        double vertical = Math.Max(0, ((double)fit.Height - (double)display.Height * zoom) / 2);
        return new UIEdgeInsets(
            (nfloat)((double)_fitInsets.Top + vertical),
            (nfloat)((double)_fitInsets.Left + horizontal),
            (nfloat)((double)_fitInsets.Bottom + vertical),
            (nfloat)((double)_fitInsets.Right + horizontal));
    }

    /// <summary>从视口数学直接求视口中心（适应区中心）的归一化图像点：布局重建时滚动视图的 frame 已变，不能用它反算。</summary>
    private (double U, double V) ViewportCenterImagePoint() => _viewport.CenterUV;

    /// <summary>视图坐标点对应的归一化图像点（显示朝向 0–1，越界钳制）；与 <see cref="ViewPoint"/> 互逆，验收也用它核对锚点。</summary>
    /// <param name="point">主图视图坐标（点）。</param>
    internal (double U, double V) ImagePointAt(CGPoint point)
    {
        var display = FitContentSize();
        double zoom = Math.Max(ZoomEpsilon, (double)_scroll.ZoomScale);
        if ((double)display.Width <= 0 || (double)display.Height <= 0) return (.5, .5);
        double contentX = ((double)point.X + (double)_scroll.ContentOffset.X) / zoom;
        double contentY = ((double)point.Y + (double)_scroll.ContentOffset.Y) / zoom;
        return (Math.Clamp(contentX / (double)display.Width, 0, 1), Math.Clamp(contentY / (double)display.Height, 0, 1));
    }

    /// <summary>滚动视图委托：缩放与位移都直接驱动视口，不做延迟合并。</summary>
    private sealed class ScrollDelegate : UIScrollViewDelegate
    {
        private readonly iOSPhotoView _owner;

        /// <summary>绑定宿主视图。</summary>
        /// <param name="owner">主图宿主。</param>
        public ScrollDelegate(iOSPhotoView owner) => _owner = owner;

        /// <summary>声明透明内容视图为缩放目标；没有它 UIKit 不会响应捏合，zoomScale 永不变化。</summary>
        /// <param name="scrollView">滚动视图。</param>
        /// <returns>缩放内容视图。</returns>
        public override UIView ViewForZoomingInScrollView(UIScrollView scrollView) => _owner._zoomContent;

        /// <summary>用户开始拖动：中止进行中的程序化缩放动画。</summary>
        /// <param name="scrollView">滚动视图。</param>
        public override void DraggingStarted(UIScrollView scrollView) => _owner.OnUserGestureStarted();

        /// <summary>用户开始捏合缩放：中止进行中的程序化缩放动画。</summary>
        /// <param name="scrollView">滚动视图。</param>
        /// <param name="view">缩放内容视图。</param>
        public override void ZoomingStarted(UIScrollView scrollView, UIView? view) => _owner.OnUserGestureStarted();

        /// <summary>捏合缩放中每帧回调。</summary>
        /// <param name="scrollView">滚动视图。</param>
        public override void DidZoom(UIScrollView scrollView) => _owner.OnDidZoom(scrollView);

        /// <summary>位移（拖动、惯性、回弹）回调。</summary>
        /// <param name="scrollView">滚动视图。</param>
        public override void Scrolled(UIScrollView scrollView) => _owner.OnScrolled(scrollView);

        /// <summary>缩放结束（用户捏合或程序化动画）：解除程序化标记并按当前状态收尾。</summary>
        /// <param name="scrollView">滚动视图。</param>
        /// <param name="view">缩放内容视图。</param>
        /// <param name="scale">结束时的 zoomScale。</param>
        public override void ZoomingEnded(UIScrollView scrollView, UIView view, nfloat scale)
            => _owner.OnZoomingEnded();
    }

    /// <summary>显示链接回调目标（CADisplayLink 需要 ObjC 选择器入口，且由宿主强引用保活）。</summary>
    private sealed class DisplayLinkTarget : NSObject
    {
        private readonly Action _tick;

        public DisplayLinkTarget(Action tick) => _tick = tick;

        [Export("handleZoomDisplayLink:")]
        public void Tick(CADisplayLink link) => _tick();
    }

    /// <summary>
    /// 记录真实落指点与抬指点的单指平移识别器（INPUT-06）：
    /// <see cref="UIPanGestureRecognizer.TranslationInView"/> 从系统识别阈值后才开始计位移，会比实际手指滑动短约 10pt；
    /// 从 <c>TouchesBegan</c> 起算总位移使 iOS 与 Android/Web 的 <c>image.swipe.threshold</c> 体验完全一致。
    /// </summary>
    private sealed class SwipePanGestureRecognizer : UIPanGestureRecognizer
    {
        private CGPoint _startPoint;
        private CGPoint _endPoint;
        private bool _hasPoints;

        /// <summary>本次触摸轮次是否出现过第二根手指（出现即作废本次轻扫）。</summary>
        internal bool SawMultiTouch { get; private set; }

        public SwipePanGestureRecognizer(Action<UIPanGestureRecognizer> action) : base(action) { }

        public override void TouchesBegan(NSSet touches, UIEvent evt)
        {
            int total = (int)(evt.AllTouches?.Count ?? touches.Count);
            if (total > 1)
            {
                SawMultiTouch = true;
            }
            else if (!_hasPoints && touches.AnyObject is UITouch touch && View != null)
            {
                _startPoint = _endPoint = touch.LocationInView(View);
                _hasPoints = true;
            }
            base.TouchesBegan(touches, evt);
        }

        public override void TouchesMoved(NSSet touches, UIEvent evt)
        {
            if (touches.AnyObject is UITouch touch && View != null)
                _endPoint = touch.LocationInView(View);
            base.TouchesMoved(touches, evt);
        }

        public override void TouchesEnded(NSSet touches, UIEvent evt)
        {
            if (touches.AnyObject is UITouch touch && View != null)
                _endPoint = touch.LocationInView(View);
            base.TouchesEnded(touches, evt);
        }

        public override void Reset()
        {
            _hasPoints = false;
            SawMultiTouch = false;
            base.Reset();
        }

        internal CGPoint TotalTranslation(UIView view)
            => _hasPoints
                ? new CGPoint(_endPoint.X - _startPoint.X, _endPoint.Y - _startPoint.Y)
                : TranslationInView(view);
    }

    /// <summary>轻扫与滚动视图平移并存：适应态轻扫翻页时背景仍可做回弹，两者都拿到完整手势。</summary>
    private sealed class SimultaneousRecognizerDelegate : UIGestureRecognizerDelegate
    {
        /// <summary>允许与滚动视图的平移识别器同时识别。</summary>
        /// <param name="gestureRecognizer">本识别器。</param>
        /// <param name="otherGestureRecognizer">其他识别器。</param>
        /// <returns>始终允许。</returns>
        public override bool ShouldRecognizeSimultaneously(UIGestureRecognizer gestureRecognizer, UIGestureRecognizer otherGestureRecognizer) => true;
    }

    /// <summary>
    /// 触控板连续滚动识别器委托：带有效用户修饰键或主图处于适应态才启动，
    /// 放大态无修饰键直接失败，把平移与系统惯性留给滚动视图。
    /// </summary>
    private sealed class TrackpadScrollDelegate : UIGestureRecognizerDelegate
    {
        private readonly iOSPhotoView _owner;

        public TrackpadScrollDelegate(iOSPhotoView owner) => _owner = owner;

        /// <summary>带修饰键（缩放/绑定命令）或适应态（双指轻扫翻页）才接管连续滚动。</summary>
        /// <param name="recognizer">触控板连续滚动识别器。</param>
        /// <returns>是否允许启动识别。</returns>
        public override bool ShouldBegin(UIGestureRecognizer recognizer)
        {
            const UIKeyModifierFlags UserModifiers = UIKeyModifierFlags.Command | UIKeyModifierFlags.Control
                | UIKeyModifierFlags.Alternate | UIKeyModifierFlags.Shift;
            return (recognizer.ModifierFlags & UserModifiers) != 0 || _owner._viewport.IsFit;
        }

        /// <summary>不阻塞其它合法手势（双击、捏合、单指轻扫）。</summary>
        /// <param name="gestureRecognizer">本识别器。</param>
        /// <param name="otherGestureRecognizer">其他识别器。</param>
        /// <returns>始终允许。</returns>
        public override bool ShouldRecognizeSimultaneously(UIGestureRecognizer gestureRecognizer, UIGestureRecognizer otherGestureRecognizer) => true;
    }
}
