using System;
using System.Collections.Generic;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 玻璃圆按钮（SHELL-12）：Material 3 图标按钮样式 <c>Widget.PhotoViewer.GlassButton</c> 承载常态底材、
/// 状态层与涟漪；常态底材取 <c>color.toolbar.button.tint</c> 与 <c>shell.glass.button.tint.opacity</c> 的同一色层，
/// Fluent UI System Icons 字形放在 Material 图标槽并按字形单元中心居中，尺寸固定 <c>shell.glass.button.size</c>，
/// 不随内容拉宽；禁用只把内容降到 <c>color.toolbar.disabled.content.alpha</c>，底色与几何不变。
/// </summary>
internal sealed class AndroidGlassButton : MaterialButton, IGlassAnchorContent
{
    private string _glyph;
    private readonly string? _number;
    private readonly bool _solid;
    private bool _glassAnchored;
    private bool _suppressScene;
    private bool _transparentFill;
    private bool _active;
    private bool _filterActive;
    private ColorStateList? _glassBackgroundTint;
    private ColorStateList? _glassStrokeColor;
    private int _glassStrokeWidth;

    /// <summary>玻璃层内容或状态变化（由绘制层订阅，用于让玻璃层重绘）。</summary>
    public event Action? GlassContentInvalidated;

    /// <summary>按钮边长（dp）。</summary>
    internal static double Size => DesignTokens.ShellGlassButtonSize;

    /// <summary>建一个图标按钮。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="glyph">Fluent UI System Icons 字形。</param>
    /// <param name="description">读屏名称（与按钮语义一致）。</param>
    /// <param name="solid">是否取实心图标字体（评分快捷命令的星底）。</param>
    /// <param name="number">评分快捷命令的星级（1–5 叠在星形中心，"0" 为零清叉、不叠数字；null 表示非评分命令）。</param>
    public AndroidGlassButton(Context context, string glyph, string description, bool solid = false,
        string? number = null) : base(context, null, Resource.Attribute.pvGlassButtonStyle)
    {
        _glyph = glyph;
        _number = number;
        _solid = solid;
        ContentDescription = description;
        CornerRadius = (int)Math.Round(Size / 2 * AndroidUiTheme.Density(context));
        BackgroundTintList = ColorStateList.ValueOf(AndroidUiTheme.GlassButtonFill);
        Focusable = true;
        Clickable = true;
        var icon = new AndroidGlyphDrawable(context, _glyph, solid, number == "0" ? null : number,
            DesignTokens.ToolbarCommandGlyphFontSize, clipTo: this);
        Icon = icon;
        IconSize = icon.IntrinsicWidth;
        IconTint = ContentColors(false);
    }

    /// <summary>
    /// 命令图标启用态（TOOLBAR-12）：可用且处于对应状态时取系统蓝，其余保持常态主文字色；
    /// 禁用优先，按钮不可用时始终走禁用内容强调。只改内容色，不碰底材、描边与几何。
    /// </summary>
    /// <param name="active">是否处于启用态。</param>
    internal void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (_filterActive) return;
        var colors = ContentColors(active);
        IconTint = colors;
        Invalidate();
    }

    /// <summary>筛选入口是否处于激活星级筛选态（FILTER-08）。</summary>
    internal bool IsFilterActive => _filterActive;

    /// <summary>
    /// FILTER-08：移动端筛选入口激活星级筛选时切为半透明系统蓝玻璃、蓝亮描边、纯白字形，
    /// 单选具体星级条件时同步切换为对应筛选图标。
    /// </summary>
    /// <param name="active">是否激活了非「全部」的星级筛选。</param>
    /// <param name="glyph">对应字形。</param>
    internal void SetFilterActive(bool active, string glyph)
    {
        bool glyphChanged = !string.Equals(_glyph, glyph, StringComparison.Ordinal);
        if (_filterActive == active && !glyphChanged) return;
        _filterActive = active;
        if (glyphChanged)
        {
            _glyph = glyph;
            var icon = new AndroidGlyphDrawable(Context!, _glyph, _solid, _number == "0" ? null : _number,
                DesignTokens.ToolbarCommandGlyphFontSize, clipTo: this);
            Icon = icon;
            IconSize = icon.IntrinsicWidth;
        }
        var colors = active
            ? ColorStateList.ValueOf(AndroidUiTheme.FromToken(DesignTokens.ColorFilterToggleCheckedForeground))
            : ContentColors(_active);
        IconTint = colors;
        if (!_glassAnchored && !_transparentFill)
        {
            BackgroundTintList = ColorStateList.ValueOf(active
                ? AndroidUiTheme.FromToken(DesignTokens.ColorFilterActiveBackground)
                : AndroidUiTheme.GlassButtonFill);
            StrokeColor = active
                ? ColorStateList.ValueOf(AndroidUiTheme.FromToken(DesignTokens.ColorFilterActiveBorder))
                : ColorStateList.ValueOf(Color.Transparent!);
            StrokeWidth = active ? AndroidUiTheme.DpPx(this, DesignTokens.ShellGlassBorderWidth) : 0;
        }
        Invalidate();
    }

    /// <summary>当前使用的字形（验收读取）。</summary>
    internal string Glyph => _glyph;

    /// <summary>本按钮的材质与图标是否由玻璃控件层绘制（验收读取）。</summary>
    internal bool IsGlassAnchored => _glassAnchored;

    /// <summary>玻璃层使用的表面色：激活筛选态取系统蓝玻璃色，可勾选入口按 checked 态取值（验收读取）。</summary>
    internal Color GlassSurfaceColor
    {
        get
        {
            if (_transparentFill) return Color.Transparent!;
            if (_filterActive) return AndroidUiTheme.FromToken(DesignTokens.ColorFilterActiveBackground);
            if (!_glassAnchored || !Checkable) return AndroidUiTheme.GlassButtonFill;
            return _glassBackgroundTint is { } tint
                ? AndroidUiTheme.FromToken(unchecked((uint)tint.GetColorForState(GetDrawableState(), Color.Transparent)))
                : AndroidUiTheme.GlassButtonFill;
        }
    }

    /// <summary>玻璃层使用的描边色（激活筛选态或可勾选入口的 checked 态；验收读取）。</summary>
    internal Color GlassBorderColor
    {
        get
        {
            if (_filterActive && !_transparentFill)
                return AndroidUiTheme.FromToken(DesignTokens.ColorFilterActiveBorder);
            if (!_glassAnchored || _glassStrokeWidth <= 0 || _glassStrokeColor is not { } stroke)
                return Color.Transparent!;
            return AndroidUiTheme.FromToken(unchecked((uint)stroke.GetColorForState(
                GetDrawableState(), Color.Transparent)));
        }
    }

    /// <summary>玻璃层使用的描边宽度（px，验收读取）。</summary>
    internal int GlassBorderWidth
    {
        get
        {
            if (_filterActive && !_transparentFill)
                return AndroidUiTheme.DpPx(this, DesignTokens.ShellGlassBorderWidth);
            return _glassAnchored ? _glassStrokeWidth : 0;
        }
    }

    /// <summary>
    /// 把材质与图标交给玻璃控件层绘制：本视图保持透明，保留背景色/状态层供绘制层取色；
    /// 按钮仍是真实视图，承担布局、点击、焦点与读屏。
    /// </summary>
    internal void UseGlassAnchor()
    {
        if (_glassAnchored) return;
        _glassAnchored = true;
        _suppressScene = true;
        _glassBackgroundTint = BackgroundTintList;
        _glassStrokeColor = StrokeColor;
        _glassStrokeWidth = StrokeWidth;
        BackgroundTintList = ColorStateList.ValueOf(Color.Transparent!);
        StrokeWidth = 0;
        RippleColor = null;
        StateListAnimator = null;
        Elevation = 0;
        Invalidate();
    }

    /// <summary>玻璃控件层调用：在当前画布本地坐标绘制按钮内容（不含玻璃材质与背景）。</summary>
    /// <param name="canvas">已平移到按钮本地原点的画布。</param>
    internal void DrawGlassContent(Canvas canvas)
    {
        if (!_glassAnchored)
        {
            Draw(canvas);
            return;
        }
        base.OnDraw(canvas);
        base.DispatchDraw(canvas);
    }

    /// <inheritdoc />
    public override void Invalidate()
    {
        base.Invalidate();
        GlassContentInvalidated?.Invoke();
    }

    /// <summary>场景内不绘制自身内容；内容由玻璃控件层按锚点重绘。</summary>
    /// <param name="canvas">画布。</param>
    protected override void OnDraw(Canvas? canvas)
    {
        if (_suppressScene) return;
        base.OnDraw(canvas!);
    }

    /// <summary>场景内不绘制子内容。</summary>
    /// <param name="canvas">画布。</param>
    protected override void DispatchDraw(Canvas? canvas)
    {
        if (_suppressScene) return;
        base.DispatchDraw(canvas!);
    }

    /// <summary>评分快捷命令的星级（null 表示非评分命令；"0" 为零清叉、不叠数字）。</summary>
    internal string? Number => _number;

    /// <summary>按钮实际底色（验收读取）：玻璃锚点返回绘制层表面色。</summary>
    internal Color FillColorForChecks => _glassAnchored
        ? (_transparentFill ? Color.Transparent! : GlassSurfaceColor)
        : new(BackgroundTintList?.DefaultColor ?? 0);

    /// <summary>按钮在指定状态下的实际底色（验收读取；用于可勾选入口的未选中态）。</summary>
    /// <param name="state">视图状态。</param>
    /// <returns>该状态的底色。</returns>
    internal Color FillColorForStateForChecks(int[] state)
    {
        var tint = _glassAnchored ? _glassBackgroundTint : BackgroundTintList;
        return tint == null ? Color.Transparent : new(tint.GetColorForState(state, Color.Transparent));
    }

    /// <summary>字形颜色：常态主色或启用态系统蓝，禁用按令牌降内容强调（不改底色）。</summary>
    private static ColorStateList ContentColors(bool active)
    {
        var primary = active ? AndroidUiTheme.CommandActiveForeground : AndroidUiTheme.TextPrimary;
        int alpha = (int)Math.Round(255 * DesignTokens.ColorToolbarDisabledContentAlpha);
        return new ColorStateList(
            [new[] { global::Android.Resource.Attribute.StateEnabled }, []],
            [primary.ToArgb(), Color.Argb(alpha, Color.GetRedComponent(primary),
                Color.GetGreenComponent(primary), Color.GetBlueComponent(primary)).ToArgb()]);
    }

    /// <summary>固定分段尺寸：先让按钮以最终外框建立内容布局（图标槽居中依赖它），再强制精确外框。</summary>
    /// <param name="widthMeasureSpec">宽约束。</param>
    /// <param name="heightMeasureSpec">高约束。</param>
    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        int width = MeasureSpec.GetSize(widthMeasureSpec);
        int height = MeasureSpec.GetSize(heightMeasureSpec);
        base.OnMeasure(MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly),
            MeasureSpec.MakeMeasureSpec(height, MeasureSpecMode.Exactly));
        SetMeasuredDimension(width, height);
    }

    /// <summary>
    /// 验收用：按产品真实绘制路径把按钮内容画到调用方画布（玻璃锚点为控件层内容，其余为按钮自绘），
    /// 供墨迹探针与无界参照字形逐像素比较。
    /// </summary>
    /// <param name="canvas">画布（按钮本地坐标）。</param>
    internal void DrawContentForChecks(Canvas canvas) => DrawGlassContent(canvas);

    /// <summary>验收用：按钮局部坐标中的预期图标槽。Drawable.Bounds 未包含 TextView 绘制复合图标时的画布平移。</summary>
    internal Rect IconSlotForChecks
    {
        get
        {
            int size = IconForChecks?.SlotPx ?? 0;
            int left = (Width - size) / 2, top = (Height - size) / 2;
            return new Rect(left, top, left + size, top + size);
        }
    }

    /// <summary>验收用：图标字形。</summary>
    internal AndroidGlyphDrawable IconForChecks => (AndroidGlyphDrawable)Icon!;

    /// <summary>合体分段用透明底：状态层与涟漪仍由 Material 背景绘制，胶囊外形只由容器一层承担。</summary>
    internal void UseTransparentFill()
    {
        _transparentFill = true;
        BackgroundTintList = ColorStateList.ValueOf(Color.Transparent);
        CornerRadius = 0;
    }
}

/// <summary>胶囊内一段：字形、读屏名称、命令标识与可用性。</summary>
/// <param name="Glyph">Fluent UI System Icons 字形。</param>
/// <param name="Description">读屏名称（与宽形态命令同源）。</param>
/// <param name="Command">共享命令标识；null 表示纯动作段（筛选/更多、上下张）。</param>
/// <param name="Enabled">是否可用（无照片时除打开文件外禁用）。</param>
/// <param name="Solid">评分快捷命令的实心星底。</param>
/// <param name="Number">评分快捷命令叠在星形中心的数字。</param>
/// <param name="Active">是否处于启用态（TOOLBAR-12）；禁用时由按钮可用性优先。</param>
internal readonly record struct GlassComboSegment(
    string Glyph,
    string Description,
    string? Command = null,
    bool Enabled = true,
    bool Solid = false,
    string? Number = null,
    bool Active = false);

/// <summary>
/// 同胶囊玻璃按钮组（SHELL-08、SHELL-09）：Material <see cref="MaterialCardView"/> 胶囊容器承载材质，
/// 内部一至三段透明底的 <see cref="AndroidGlassButton"/>，胶囊只由容器一层绘制，不画分隔线；
/// 每段是独立可聚焦、可点按、带读屏名称的动作按钮（不是分段选择控件），镜像时只交换段的视觉顺序。
/// 筛选/更多与上下张为固定两段，手机可选命令组按生效命令动态 1–3 段。
/// </summary>
internal sealed class AndroidGlassCombo : MaterialCardView, IGlassAnchorContent
{
    private readonly List<AndroidGlassButton> _segments = [];
    private readonly List<GlassComboSegment> _segmentModels = [];
    private bool _vertical;
    private bool _mirrored;
    private bool _glassAnchored;
    private bool _suppressScene;

    /// <summary>玻璃层内容或状态变化（段按钮的状态也会冒泡到这里）。</summary>
    public event Action? GlassContentInvalidated;

    /// <summary>建空胶囊容器（手机可选命令组按生效命令填段）。</summary>
    /// <param name="context">宿主上下文。</param>
    public AndroidGlassCombo(Context context) : base(context)
    {
        CardElevation = 0;
        StrokeWidth = 0;
        SetCardBackgroundColor(AndroidUiTheme.GlassButtonFill);
        SetContentPadding(0, 0, 0, 0);
        Clickable = false;
        SetClipChildren(true);
        ClipToOutline = true;
    }

    /// <summary>建两段合体按钮。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="firstGlyph">前段字形。</param>
    /// <param name="firstDescription">前段读屏名称。</param>
    /// <param name="secondGlyph">后段字形。</param>
    /// <param name="secondDescription">后段读屏名称。</param>
    public AndroidGlassCombo(Context context, string firstGlyph, string firstDescription,
        string secondGlyph, string secondDescription) : this(context)
    {
        SetSegments([new GlassComboSegment(firstGlyph, firstDescription),
            new GlassComboSegment(secondGlyph, secondDescription)]);
    }

    /// <summary>两段合体（筛选/更多、上下张）的边长（dp）。</summary>
    internal static double Size => AndroidGlassButton.Size * 2;

    /// <summary>命令段被点按时触发（参数为共享命令标识）。</summary>
    internal event Action<string>? CommandActivated;

    /// <summary>前段按钮（验收读屏/命中用）。</summary>
    internal AndroidGlassButton First => _segments[0];

    /// <summary>后段按钮。</summary>
    internal AndroidGlassButton Second => _segments[1];

    /// <summary>当前段数（验收读取）。</summary>
    internal int SegmentCount => _segments.Count;

    /// <summary>全部段按钮（验收读取）。</summary>
    internal IReadOnlyList<AndroidGlassButton> SegmentsForChecks => _segments;

    /// <summary>是否竖排（横屏控制栏的命令组）。</summary>
    internal bool Vertical => _vertical;

    /// <summary>横排时前段是否落在容器末端（刘海在右的手机横屏镜像）。</summary>
    internal bool Mirrored => _mirrored;

    /// <summary>胶囊容器实际底色（验收读取）：玻璃锚点返回绘制层表面色。</summary>
    internal Color FillColorForChecks => _glassAnchored
        ? AndroidUiTheme.GlassButtonFill
        : new(CardBackgroundColor?.DefaultColor ?? 0);

    /// <summary>本合体的胶囊材质是否由玻璃控件层绘制（验收读取）。</summary>
    internal bool IsGlassAnchored => _glassAnchored;

    /// <summary>交给玻璃控件层绘制：整块胶囊材质由绘制层承担，段按钮只保留内容与命中。</summary>
    internal void UseGlassAnchor()
    {
        if (_glassAnchored) return;
        _glassAnchored = true;
        _suppressScene = true;
        SetCardBackgroundColor(Color.Transparent!);
        StrokeWidth = 0;
        CardElevation = 0;
        foreach (var button in _segments) button.UseGlassAnchor();
        Invalidate();
    }

    /// <summary>玻璃控件层调用：按真实段矩形绘制各段内容（不含胶囊材质）。</summary>
    /// <param name="canvas">已平移到合体本地原点的画布。</param>
    internal void DrawGlassContent(Canvas canvas)
    {
        foreach (var button in _segments)
        {
            if (button.Visibility != ViewStates.Visible) continue;
            int save = canvas.Save();
            try
            {
                canvas.Translate(button.Left, button.Top);
                if (button.IsFilterActive && button.Width > 0 && button.Height > 0)
                {
                    float w = button.Width;
                    float h = button.Height;
                    float radius = Math.Min(w, h) / 2f;
                    float stroke = AndroidUiTheme.Dp(Context!, DesignTokens.ShellGlassBorderWidth);
                    using var fillPaint = AndroidUiTheme.Paint(AndroidUiTheme.FromToken(DesignTokens.ColorFilterActiveBackground));
                    canvas.DrawRoundRect(0, 0, w, h, radius, radius, fillPaint);
                    using var borderPaint = new Paint(PaintFlags.AntiAlias)
                    {
                        Color = AndroidUiTheme.FromToken(DesignTokens.ColorFilterActiveBorder),
                        StrokeWidth = stroke,
                    };
                    borderPaint.SetStyle(Paint.Style.Stroke);
                    float half = stroke / 2f;
                    canvas.DrawRoundRect(half, half, w - half, h - half, Math.Max(0, radius - half), Math.Max(0, radius - half), borderPaint);
                }
                button.DrawGlassContent(canvas);
            }
            finally
            {
                canvas.RestoreToCount(save);
            }
        }
    }

    /// <inheritdoc />
    public override void Invalidate()
    {
        base.Invalidate();
        GlassContentInvalidated?.Invoke();
    }

    /// <summary>场景内不绘制段内容；内容由玻璃控件层按锚点重绘。</summary>
    /// <param name="canvas">画布。</param>
    protected override void DispatchDraw(Canvas? canvas)
    {
        if (_suppressScene) return;
        base.DispatchDraw(canvas!);
    }

    /// <summary>设置排布方向：横排各段左右相接，竖排各段上下相接。</summary>
    /// <param name="vertical">是否竖排。</param>
    internal void SetVertical(bool vertical)
    {
        if (_vertical == vertical) return;
        _vertical = vertical;
        RequestLayout();
    }

    /// <summary>设置横排镜像：各段整体反向排布，与镜像后的真实槽位一致。</summary>
    /// <param name="mirrored">是否镜像。</param>
    internal void SetMirrored(bool mirrored)
    {
        if (_mirrored == mirrored) return;
        _mirrored = mirrored;
        RequestLayout();
    }

    /// <summary>
    /// 按顺序设置各段：命令标识、字形与叠字决定是否重建子按钮，读屏名称与可用性每次就地更新。
    /// 段数变化时不残留旧按钮。
    /// </summary>
    /// <param name="segments">从上到下/从左到右的段。</param>
    internal void SetSegments(IReadOnlyList<GlassComboSegment> segments)
    {
        bool rebuild = segments.Count != _segments.Count;
        if (!rebuild)
        {
            for (int index = 0; index < segments.Count; index++)
                if (SegmentKey(_segmentModels[index]) != SegmentKey(segments[index])) rebuild = true;
        }
        if (rebuild)
        {
            foreach (var button in _segments)
            {
                RemoveView(button);
                button.Dispose();
            }
            _segments.Clear();
            _segmentModels.Clear();
            foreach (var segment in segments)
            {
                var button = new AndroidGlassButton(Context!, segment.Glyph, segment.Description,
                    solid: segment.Solid, number: segment.Number);
                string? command = segment.Command;
                button.UseTransparentFill();
                button.Click += (_, _) =>
                {
                    if (button.Enabled && command != null) CommandActivated?.Invoke(command);
                };
                button.GlassContentInvalidated += OnSegmentInvalidated;
                if (_glassAnchored) button.UseGlassAnchor();
                AddView(button);
                _segments.Add(button);
                _segmentModels.Add(segment);
            }
        }
        bool changed = rebuild;
        for (int index = 0; index < segments.Count; index++)
        {
            var button = _segments[index];
            if (button.ContentDescription != segments[index].Description)
            {
                button.ContentDescription = segments[index].Description;
                changed = true;
            }
            if (button.Enabled != segments[index].Enabled)
            {
                button.Enabled = segments[index].Enabled;
                changed = true;
            }
            _segmentModels[index] = segments[index];
            button.SetActive(button.Enabled && segments[index].Active);
        }
        if (!changed) return;
        RequestLayout();
        Invalidate();
    }

    /// <summary>TOOLBAR-12：手机竖屏/横屏命令段与宽形态共用同一启用态；只改内容色，不触发布局。</summary>
    /// <param name="state">当前共享命令状态。</param>
    internal void ApplyCommandState(ToolbarCommandState state)
    {
        for (int index = 0; index < _segments.Count && index < _segmentModels.Count; index++)
        {
            var segment = _segmentModels[index];
            var button = _segments[index];
            button.SetActive(button.Enabled && segment.Command != null && state.IsActive(segment.Command));
        }
    }

    private static string SegmentKey(in GlassComboSegment segment)
        => $"{segment.Command}|{segment.Glyph}|{segment.Solid}|{segment.Number}";

    private void OnSegmentInvalidated() => Invalidate();

    /// <summary>各段等分容器的轴长；镜像只改变视觉顺序。</summary>
    /// <param name="changed">是否变化。</param>
    /// <param name="l">左。</param>
    /// <param name="t">上。</param>
    /// <param name="r">右。</param>
    /// <param name="b">下。</param>
    protected override void OnLayout(bool changed, int l, int t, int r, int b)
    {
        int width = r - l, height = b - t, count = _segments.Count;
        if (count == 0) return;
        if (_vertical)
        {
            for (int index = 0; index < count; index++)
                _segments[index].Layout(0, index * height / count, width, (index + 1) * height / count);
            return;
        }
        for (int position = 0; position < count; position++)
        {
            var button = _mirrored ? _segments[count - 1 - position] : _segments[position];
            button.Layout(position * width / count, 0, (position + 1) * width / count, height);
        }
    }

    /// <summary>各段精确测量为等分容器尺寸，不参与内容撑开；圆角取实际交叉轴的一半。</summary>
    /// <param name="widthMeasureSpec">宽约束。</param>
    /// <param name="heightMeasureSpec">高约束。</param>
    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        int width = MeasureSpec.GetSize(widthMeasureSpec), height = MeasureSpec.GetSize(heightMeasureSpec);
        SetMeasuredDimension(width, height);
        float radius = Math.Min(width, height) / 2f;
        if (Math.Abs(Radius - radius) > .5f) Radius = radius;
        int count = Math.Max(1, _segments.Count);
        int childWidth = _vertical ? width : width / count;
        int childHeight = _vertical ? height / count : height;
        foreach (var button in _segments)
            button.Measure(MeasureSpec.MakeMeasureSpec(childWidth, MeasureSpecMode.Exactly),
                MeasureSpec.MakeMeasureSpec(childHeight, MeasureSpecMode.Exactly));
    }
}
