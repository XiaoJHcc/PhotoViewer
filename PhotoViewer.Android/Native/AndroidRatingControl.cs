using System;
using System.Collections.Generic;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Graphics.Drawables.Shapes;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.Core.View;
using AndroidX.Core.View.Accessibility;
using AndroidX.CustomView.Widget;
using Google.Android.Material.Card;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Platform;
using PhotoViewer.Shared;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 星级控件（RATING-07）：Material <see cref="MaterialCardView"/> 胶囊外层承载材质与状态层，
/// 槽位、字形与命中全部取共享 <see cref="RatingControlGeometry"/>；展开态六格可点，
/// 紧凑态按共享星簇绘制并作为星级弹窗入口（起手即打开，手势由 <see cref="Popup"/> 继续跟踪）。
/// 展开态逐格悬停/按下在槽位内画内切正圆，胶囊外轮廓不变；
/// 读屏经 <see cref="ExploreByTouchHelper"/> 暴露槽位、0–5 的可调节范围与增减动作。
/// </summary>
internal sealed class AndroidRatingControl : MaterialCardView, IGlassAnchorContent
{
    private readonly Paint _starActive;
    private readonly Paint _starInactive;
    private readonly Paint _starClear;
    private readonly Paint _conflictPaint;
    private readonly Paint _compactOcclusionPaint;
    private readonly Paint _compactDigitPaint;
    private readonly RippleDrawable[] _slotRipples = new RippleDrawable[RatingControlGeometry.SlotCount];
    private readonly ColorStateList _stateLayer;
    private readonly Paint _focusPaint;
    private readonly RatingAccessibilityHelper _accessibility;
    private bool _conflict;
    private int _rating;
    private int? _compactPreview;
    private bool _enabled = true;
    private int _hoverSlot = -1;
    private int _pressedSlot = -1;
    private bool _forwarding;
    private bool _capsuleHovered;
    private RatingGesture? _ratingGesture;
    private bool _glassAnchored;
    private bool _suppressScene;

    /// <summary>玻璃层内容或状态变化（星级、悬停/按下、焦点等）。</summary>
    public event Action? GlassContentInvalidated;

    /// <summary>星级写回入口（0–5；冲突时 0 号不写值，改由宿主打开弹窗）。</summary>
    internal event Action<int>? RateRequested;

    /// <summary>打开星级弹窗（紧凑态起手、展开态冲突三角与读屏激活）。</summary>
    internal event Action? PopupRequested;

    /// <summary>宿主注入的星级弹窗：紧凑态把同一次触摸转发给它（展开态不参与）。</summary>
    internal AndroidRatingPopup? Popup { get; set; }

    /// <summary>胶囊是否横排（竖屏底行为 true，横屏控制栏为 false）。</summary>
    internal bool Horizontal { get; set; } = true;

    /// <summary>胶囊主轴长度（dp，取布局落定后的视图宽高）。</summary>
    internal double SlotMain => Horizontal ? Width : Height;

    /// <summary>当前形态（验收读取）。</summary>
    internal RatingControlForm Form => RatingControlGeometry.ResolveForm(SlotMain / AndroidUiTheme.Density(Context!));

    /// <summary>紧凑态当前的视觉呈现（星簇或图标加数字；验收读取）。</summary>
    internal RatingCompactStyle CompactStyle
        => RatingControlGeometry.ResolveCompactStyle(SlotMain / AndroidUiTheme.Density(Context!), _conflict);

    /// <summary>紧凑态滑动选星期间的实时预览值（验收读取；null 表示显示真值）。</summary>
    internal int? CompactPreviewForChecks => _compactPreview;

    /// <summary>
    /// 紧凑态滑动选星期间同步预览星级到胶囊（星簇与图标加数字同步反映；null 回到真值）。
    /// </summary>
    /// <param name="preview">预览星级（0–5），null 清除预览。</param>
    internal void SetPreview(int? preview)
    {
        int? normalized = preview is { } value ? Math.Clamp(value, 0, RatingControlGeometry.SlotCount - 1) : null;
        if (_compactPreview == normalized) return;
        _compactPreview = normalized;
        Invalidate();
    }

    /// <summary>悬停槽位（-1 表示没有；验收读取）。</summary>
    internal int HoverSlotForChecks => _hoverSlot;

    /// <summary>按下槽位（-1 表示没有；验收读取）。</summary>
    internal int PressedSlotForChecks => _pressedSlot;

    /// <summary>评分槽位当前是否接受输入（验收读取）。</summary>
    internal bool EnabledForChecks => _enabled;

    /// <summary>胶囊实际底色（验收读取）：玻璃锚点返回绘制层表面色。</summary>
    internal Color FillColorForChecks => _glassAnchored
        ? AndroidUiTheme.GlassButtonFill
        : new(CardBackgroundColor?.DefaultColor ?? 0);

    /// <summary>本控件的胶囊材质是否由玻璃控件层绘制（验收读取）。</summary>
    internal bool IsGlassAnchored => _glassAnchored;

    /// <summary>当前是否接受评分输入（与 <see cref="EnabledForChecks"/> 同义，供交互层判断）。</summary>
    internal bool InteractionEnabled => _enabled;

    /// <summary>交给玻璃控件层绘制：材质由绘制层承担，星排、状态层与焦点环仍由本控件绘制。</summary>
    internal void UseGlassAnchor()
    {
        if (_glassAnchored) return;
        _glassAnchored = true;
        _suppressScene = true;
        SetCardBackgroundColor(Color.Transparent!);
        StrokeWidth = 0;
        CardElevation = 0;
        Invalidate();
    }

    /// <summary>玻璃控件层调用：在当前画布本地坐标绘制星排、状态层与焦点环。</summary>
    /// <param name="canvas">已平移到控件本地原点的画布。</param>
    internal void DrawGlassContent(Canvas canvas) => DrawContent(canvas);

    /// <inheritdoc />
    public override void Invalidate()
    {
        base.Invalidate();
        GlassContentInvalidated?.Invoke();
    }

    /// <summary>逐格悬停/按下状态层颜色（验收读取）：与按钮同一状态层色板，取按下态。</summary>
    internal Color HighlightColorForChecks
        => new(_stateLayer.GetColorForState([global::Android.Resource.Attribute.StatePressed], Color.White));

    /// <summary>指定槽位的状态层（验收读取）。</summary>
    /// <param name="slot">槽位 0–5。</param>
    /// <returns>该槽位的涟漪 Drawable。</returns>
    internal RippleDrawable SlotRippleForChecks(int slot) => _slotRipples[Math.Clamp(slot, 0, RatingControlGeometry.SlotCount - 1)];

    /// <summary>指定槽位的内切正圆边界（px，验收读取）。</summary>
    /// <param name="slot">槽位 0–5。</param>
    /// <returns>该槽位的悬停/按下圆。</returns>
    internal Rect HoverCircleBoundsForChecks(int slot)
    {
        var rect = SlotRectPx(slot);
        int radius = Math.Min(rect.Width(), rect.Height()) / 2;
        int cx = rect.CenterX(), cy = rect.CenterY();
        return new Rect(cx - radius, cy - radius, cx + radius, cy + radius);
    }

    /// <summary>建星级控件。</summary>
    /// <param name="context">宿主上下文。</param>
    public AndroidRatingControl(Context context) : base(context)
    {
        Radius = (float)AndroidUiTheme.Dp(context, RatingControlGeometry.Thickness / 2);
        CardElevation = 0;
        StrokeWidth = 0;
        SetCardBackgroundColor(AndroidUiTheme.GlassButtonFill);
        SetContentPadding(0, 0, 0, 0);
        Clickable = false;
        _starActive = StarPaint(context, AndroidUiTheme.StarActive, solid: true);
        _starInactive = StarPaint(context, AndroidUiTheme.StarInactive);
        _starClear = StarPaint(context, AndroidUiTheme.StarClear);
        _conflictPaint = StarPaint(context, AndroidUiTheme.StarConflict, solid: true);
        _compactOcclusionPaint = StarPaint(context, Color.Black, solid: true);
        using (var mode = new PorterDuffXfermode(PorterDuff.Mode.DstOut!))
            _compactOcclusionPaint.SetXfermode(mode);
        _compactDigitPaint = CompactDigitPaint(context);
        _stateLayer = AndroidX.Core.Content.ContextCompat.GetColorStateList(context, Resource.Color.pv_glass_state_layer)
            ?? ColorStateList.ValueOf(Color.Transparent);
        for (int slot = 0; slot < _slotRipples.Length; slot++)
        {
            var mask = new ShapeDrawable(new OvalShape());
            var ripple = new RippleDrawable(_stateLayer, null, mask);
            ripple.SetCallback(this);
            ripple.SetVisible(true, false);
            _slotRipples[slot] = ripple;
        }
        _focusPaint = AndroidUiTheme.Paint(AndroidUiTheme.Accent, AndroidUiTheme.FocusRingWidth(context));
        Focusable = true;
        if (OperatingSystem.IsAndroidVersionAtLeast(26)) DefaultFocusHighlightEnabled = false;
        ImportantForAccessibility = ImportantForAccessibility.Yes;
        _accessibility = new RatingAccessibilityHelper(this);
        ViewCompat.SetAccessibilityDelegate(this, _accessibility);
        UpdateAccessibilityName();
    }

    private static Paint StarPaint(Context context, Color color, bool solid = false)
    {
        var paint = AndroidUiTheme.Paint(color);
        paint.TextSize = AndroidUiTheme.Dp(context, DesignTokens.ToolbarRatingGlyphFontSize);
        var typeface = solid ? AndroidUiTheme.IconSolidTypeface(context) : AndroidUiTheme.IconTypeface(context);
        if (typeface != null) paint.SetTypeface(typeface);
        return paint;
    }

    private static Paint CompactDigitPaint(Context context)
    {
        var paint = AndroidUiTheme.Paint(AndroidUiTheme.TextPrimary);
        paint.TextSize = AndroidUiTheme.Dp(context, RatingControlGeometry.CompactBadgeFontSize);
        paint.TextAlign = global::Android.Graphics.Paint.Align.Center;
        paint.FontFeatureSettings = "tnum";
        var typeface = OperatingSystem.IsAndroidVersionAtLeast(28)
            ? Typeface.Create(Typeface.Default, 600, false)
            : Typeface.Create(Typeface.Default, TypefaceStyle.Bold);
        if (typeface != null) paint.SetTypeface(typeface);
        return paint;
    }

    /// <summary>同步当前照片的评分与组级冲突态（不改变几何；真值未变时保留进行中的紧凑预览）。</summary>
    /// <param name="rating">代表文件评分。</param>
    /// <param name="conflict">组级冲突。</param>
    /// <param name="enabled">是否有当前照片。</param>
    internal void SetState(int rating, bool conflict, bool enabled)
    {
        if (_rating == rating && _conflict == conflict && _enabled == enabled) return;
        _rating = rating;
        _compactPreview = null;
        _conflict = conflict;
        _enabled = enabled;
        UpdateAccessibilityName();
        _accessibility.InvalidateRoot();
        Invalidate();
    }

    /// <summary>按槽位尺寸更新胶囊朝向；几何变化后胶囊保持自身厚度并铺满主轴。</summary>
    /// <param name="horizontal">主轴是否水平。</param>
    internal void SetOrientation(bool horizontal)
    {
        if (Horizontal == horizontal) return;
        Horizontal = horizontal;
        Invalidate();
    }

    /// <summary>六格槽位的本地像素矩形（0–5；展开态按共享步长，紧凑态按星簇中心给出可读位置）。</summary>
    /// <param name="value">星级值。</param>
    /// <returns>槽位矩形。</returns>
    internal Rect SlotRectPx(int value)
    {
        float density = (float)AndroidUiTheme.Density(Context!);
        var form = Form;
        var (control, rowLength, _) = ResolveControl();
        if (form == RatingControlForm.Compact && value == 0 && !_conflict) return new Rect();
        if (form == RatingControlForm.Expanded)
        {
            var local = RatingControlGeometry.SlotRect(value, rowLength, rowCrossFor(control), Horizontal,
                RatingControlGeometry.Slot);
            return Px(control.X + local.X, control.Y + local.Y, local.Width, local.Height, density);
        }
        return CompactGlyphRectPx(value, control, density);
    }

    /// <summary>按实际视图宽高求共享胶囊矩形与星排两轴尺寸。</summary>
    private (LayoutRect Control, double RowLength, double RowCross) ResolveControl()
    {
        double density = AndroidUiTheme.Density(Context!);
        var slotRect = new LayoutRect(0, 0, Width / density, Height / density);
        var control = RatingControlGeometry.ControlFrame(slotRect, Horizontal);
        return (control, Horizontal ? control.Width : control.Height,
            Horizontal ? control.Height : control.Width);
    }

    private double rowCrossFor(LayoutRect control) => Horizontal ? control.Height : control.Width;

    private Rect CompactGlyphRectPx(int value, LayoutRect control, float density)
    {
        double offset = RatingControlGeometry.CompactOffset(value, _conflict, Horizontal,
            Horizontal ? control.Width : control.Height);
        double glyph = RatingControlGeometry.CompactGlyph;
        double centerMain = (Horizontal ? control.X : control.Y) + (Horizontal ? control.Width : control.Height) / 2 + offset;
        double centerCross = (Horizontal ? control.Y : control.X) + (Horizontal ? control.Height : control.Width) / 2;
        return Horizontal
            ? Px(centerMain - glyph / 2, centerCross - glyph / 2, glyph, glyph, density)
            : Px(centerCross - glyph / 2, centerMain - glyph / 2, glyph, glyph, density);
    }

    private static Rect Px(double x, double y, double width, double height, float density)
        => new((int)Math.Round(x * density), (int)Math.Round(y * density),
            (int)Math.Round((x + width) * density), (int)Math.Round((y + height) * density));

    /// <summary>绘制胶囊内的星排或紧凑星簇；展开态先画槽位内的悬停/按下正圆。</summary>
    /// <param name="canvas">画布。</param>
    protected override void DispatchDraw(Canvas? canvas)
    {
        if (_suppressScene || canvas is null) return;
        base.DispatchDraw(canvas);
        DrawContent(canvas);
    }

    private void DrawContent(Canvas canvas)
    {
        float density = (float)AndroidUiTheme.Density(Context!);
        double main = SlotMain / density;
        double cross = (Horizontal ? Height : Width) / density;
        if (main <= 0 || cross <= 0) return;
        int alpha = _enabled ? 255 : (int)Math.Round(255 * DesignTokens.ColorToolbarDisabledContentAlpha);
        var form = Form;
        var (control, rowLength, rowCross) = ResolveControl();
        if (form == RatingControlForm.Expanded && _enabled)
        {
            for (int value = 0; value < RatingControlGeometry.SlotCount; value++)
                DrawSlotStateLayer(canvas, value, density);
        }
        if (form == RatingControlForm.Compact && _capsuleHovered)
        {
            // 紧凑态整胶囊高亮：与按钮/槽位同一份状态层色板（Material 悬停不透明度）。
            using var hover = AndroidUiTheme.Paint(new Color(_stateLayer.GetColorForState(
                [global::Android.Resource.Attribute.StateHovered], AndroidUiTheme.TextPrimary)));
            var rect = new RectF((float)(control.X * density), (float)(control.Y * density),
                (float)(control.MaxX * density), (float)(control.MaxY * density));
            canvas.DrawRoundRect(rect, Math.Min(rect.Width(), rect.Height()) / 2, Math.Min(rect.Width(), rect.Height()) / 2, hover);
        }
        if (form == RatingControlForm.Expanded)
        {
            for (int value = 0; value < RatingControlGeometry.SlotCount; value++)
            {
                var slot = RatingControlGeometry.SlotRect(value, rowLength, rowCross, Horizontal, RatingControlGeometry.Slot);
                double centerMain = (Horizontal ? control.X + slot.X : control.Y + slot.Y)
                    + (Horizontal ? slot.Width : slot.Height) / 2;
                double centerCross = (Horizontal ? control.Y : control.X) + (Horizontal ? control.Height : control.Width) / 2;
                float x = (float)((Horizontal ? centerMain : centerCross) * density);
                float y = (float)((Horizontal ? centerCross : centerMain) * density);
                DrawGlyph(canvas, value, x, y, density, alpha, DesignTokens.ToolbarRatingGlyphFontSize);
            }
        }
        else if (RatingControlGeometry.ResolveCompactStyle(rowLength, _conflict) == RatingCompactStyle.Badge)
        {
            DrawCompactBadge(canvas, control, density, alpha);
        }
        else
        {
            DrawCompactCluster(canvas, control, rowLength, density, alpha);
        }
        if (IsFocused && !IsInTouchMode)
        {
            float focusInset = AndroidUiTheme.FocusRingInset(Context!);
            var focus = new RectF(
                (float)(control.X * density) + focusInset, (float)(control.Y * density) + focusInset,
                (float)(control.MaxX * density) - focusInset, (float)(control.MaxY * density) - focusInset);
            canvas.DrawRoundRect(focus, focus.Height() / 2, focus.Height() / 2, _focusPaint);
        }
    }

    /// <summary>RATING-07：从 5 号星向冲突三角绘制，实心轮廓只擦除星簇图层里的下层字形。</summary>
    private void DrawCompactCluster(Canvas canvas, LayoutRect control, double length, float density, int alpha)
    {
        double centerX = control.X + control.Width / 2;
        double centerY = control.Y + control.Height / 2;
        double glyphSize = RatingControlGeometry.CompactGlyph;
        var passes = RatingControlGeometry.CompactOcclusionPasses;
        // Fluent 字形位于 1.2em 方形单元内，单元分离时可直接绘制。
        double overlapDistance = 1.2 * glyphSize * (1 + passes[0].Grow) / 2;
        bool overlaps = RatingControlGeometry.CompactStep(length, _conflict) < overlapDistance;
        int layer = overlaps
            ? canvas.SaveLayer((float)(control.X * density), (float)(control.Y * density),
                (float)(control.MaxX * density), (float)(control.MaxY * density), null)
            : 0;
        int lastStar = RatingControlGeometry.SlotCount - 1;
        for (int value = lastStar; value >= (_conflict ? 0 : 1); value--)
        {
            double offset = RatingControlGeometry.CompactOffset(value, _conflict, Horizontal, length);
            float x = (float)((centerX + (Horizontal ? offset : 0)) * density);
            float y = (float)((centerY + (Horizontal ? 0 : offset)) * density);
            if (overlaps && value < lastStar)
            {
                string mask = value == 0 ? AndroidIcons.Warning : AndroidIcons.StarFilled;
                foreach (var (grow, opacity) in passes)
                {
                    _compactOcclusionPaint.TextSize = (float)(glyphSize * grow * density);
                    _compactOcclusionPaint.Alpha = (int)Math.Round(opacity * 255);
                    AndroidUiTheme.DrawGlyphCentered(canvas, mask, _compactOcclusionPaint, x, y);
                }
            }
            DrawGlyph(canvas, value, x, y, density, alpha, glyphSize);
        }
        if (overlaps) canvas.RestoreToCount(layer);
    }

    /// <summary>
    /// RATING-07 紧凑态图标加数字模式：星簇步长低于 <see cref="RatingControlGeometry.CompactClusterMinStep"/> 时，
    /// 改为单枚图标（冲突警示三角或星形），正星配等宽半粗数字（横排左图右数、竖排上图下数），0 星仅单图标双轴居中。
    /// </summary>
    private void DrawCompactBadge(Canvas canvas, LayoutRect control, float density, int alpha)
    {
        int display = Math.Clamp(_compactPreview ?? _rating, 0, RatingControlGeometry.SlotCount - 1);
        bool showDigit = display > 0;
        double glyphSize = RatingControlGeometry.CompactGlyph;
        string iconGlyph = _conflict
            ? AndroidIcons.Warning
            : showDigit ? AndroidIcons.StarFilled : AndroidIcons.Star;
        var iconPaint = _conflict
            ? _conflictPaint
            : showDigit ? _starActive : _starInactive;

        string digit = showDigit ? display.ToString() : string.Empty;
        double digitWidth = 0;
        double digitVisualHeight = 0;
        if (showDigit)
        {
            _compactDigitPaint.TextSize = (float)(RatingControlGeometry.CompactBadgeFontSize * density);
            _compactDigitPaint.Alpha = alpha;
            using var bounds = new Rect();
            _compactDigitPaint.GetTextBounds(digit, 0, digit.Length, bounds);
            digitWidth = bounds.Width() / density;
            digitVisualHeight = bounds.Height() / density;
        }

        var rects = RatingControlGeometry.CompactBadgeLayout(
            control.Width, control.Height, Horizontal,
            glyphSize, glyphSize, digitWidth, digitVisualHeight, showDigit);

        iconPaint.TextSize = (float)(glyphSize * density);
        iconPaint.Alpha = alpha;
        float iconX = (float)((control.X + rects.Icon.X + rects.Icon.Width / 2) * density);
        float iconY = (float)((control.Y + rects.Icon.Y + rects.Icon.Height / 2) * density);
        AndroidUiTheme.DrawGlyphCentered(canvas, iconGlyph, iconPaint, iconX, iconY);

        if (showDigit)
        {
            float digitX = (float)((control.X + rects.Digit.X + rects.Digit.Width / 2) * density);
            float digitY = (float)((control.Y + rects.Digit.Y + rects.Digit.Height / 2) * density);
            AndroidUiTheme.DrawTextInkCentered(canvas, digit, _compactDigitPaint, digitX, digitY);
        }
    }

    /// <summary>
    /// 逐格状态层：原生 <see cref="RippleDrawable"/>（与按钮同一状态层色板、椭圆 mask），
    /// 边界为该槽位的内切正圆，按悬停/按下设置 state_hovered / state_pressed。
    /// </summary>
    private void DrawSlotStateLayer(Canvas canvas, int value, float density)
    {
        var rect = SlotRectPx(value);
        if (rect.Width() <= 0 || rect.Height() <= 0) return;
        int radius = Math.Min(rect.Width(), rect.Height()) / 2;
        int cx = rect.CenterX(), cy = rect.CenterY();
        var ripple = _slotRipples[value];
        ripple.SetBounds(cx - radius, cy - radius, cx + radius, cy + radius);
        int[] state = value == _pressedSlot ? _pressedState
            : value == _hoverSlot ? _hoveredState
            : _emptyState;
        ripple.SetState(state);
        ripple.Draw(canvas);
    }

    private static readonly int[] _pressedState = [global::Android.Resource.Attribute.StatePressed];
    private static readonly int[] _hoveredState = [global::Android.Resource.Attribute.StateHovered];
    private static readonly int[] _emptyState = [];

    /// <summary>按星级值绘制字形：0 为清零叉（冲突时警示三角），1–5 取实心/描边星。</summary>
    private void DrawGlyph(Canvas canvas, int value, float x, float y, float density, int alpha, double glyphSize)
    {
        if (value == 0)
        {
            if (_conflict)
            {
                _conflictPaint.TextSize = (float)(glyphSize * density);
                _conflictPaint.Alpha = alpha;
                AndroidUiTheme.DrawGlyphCentered(canvas, AndroidIcons.Warning, _conflictPaint, x, y);
                return;
            }
            _starClear.TextSize = AndroidUiTheme.Dp(Context!, DesignTokens.ToolbarRatingClearGlyphFontSize);
            _starClear.Alpha = alpha;
            AndroidUiTheme.DrawGlyphCentered(canvas, AndroidIcons.Clear, _starClear, x, y);
            return;
        }
        bool active = value <= (_ratingGesture?.Preview ?? _compactPreview ?? _rating);
        var paint = active ? _starActive : _starInactive;
        paint.TextSize = (float)(glyphSize * density);
        paint.Alpha = alpha;
        AndroidUiTheme.DrawGlyphCentered(canvas, active ? AndroidIcons.StarFilled : AndroidIcons.Star, paint, x, y);
    }

    /// <summary>
    /// 展开态按下记录槽位、抬手按槽位写回（冲突三角只打开弹窗）；
    /// 紧凑态起手即打开星级弹窗并把同一次触摸的移动/抬手/取消转发给它。
    /// </summary>
    /// <param name="e">触摸事件。</param>
    /// <returns>是否消费。</returns>
    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return false;
        if (Form == RatingControlForm.Compact)
        {
            TrackCompact(e);
            return true;
        }
        double density = AndroidUiTheme.Density(Context!);
        var (control, length, crossLength) = ResolveControl();
        double main = Horizontal ? e.GetX() / density - control.X : e.GetY() / density - control.Y;
        double cross = Horizontal ? e.GetY() / density - control.Y : e.GetX() / density - control.X;
        int value = RatingControlGeometry.ValueAt(main, length, Horizontal, RatingControlGeometry.Slot);
        bool inBand = RatingControlGeometry.InBand(cross, 0, crossLength);
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                if (!_enabled) return true;
                Parent?.RequestDisallowInterceptTouchEvent(true);
                _ratingGesture = new(Math.Max(0, _rating), forceCommit: _conflict, zeroOpensPopup: _conflict);
                _ratingGesture.Begin(main, cross, value);
                _pressedSlot = value;
                break;
            case MotionEventActions.Move when _ratingGesture is { } moving:
                int previousDisplay = moving.DisplayValue;
                moving.Move(main, cross, value, inBand);
                if (RatingGestureFeedback.SelectionChanged(previousDisplay, moving.Preview))
                    PerformHapticFeedback(OperatingSystem.IsAndroidVersionAtLeast(34)
                        ? FeedbackConstants.SegmentTick : FeedbackConstants.ClockTick);
                _pressedSlot = moving.Preview ?? -1;
                break;
            case MotionEventActions.Up when _ratingGesture is { } ending:
                var result = ending.End(main, cross, value, inBand);
                _ratingGesture = null;
                _pressedSlot = -1;
                if (!_enabled) break;
                if (result.Outcome == RatingGestureOutcome.OpenPopup) PopupRequested?.Invoke();
                else if (result.Outcome == RatingGestureOutcome.Commit) RateRequested?.Invoke(result.Value);
                break;
            case MotionEventActions.Cancel:
            case MotionEventActions.PointerDown:
                _ratingGesture = null;
                _pressedSlot = -1;
                break;
        }
        Invalidate();
        return true;
    }

    /// <summary>
    /// 紧凑胶囊的手指跟踪：起手打开弹窗并把落点交给弹窗星排，之后的移动与抬手原样转发；
    /// 无冲突纯星级入口由弹窗用共享 <see cref="CompactRatingDragGesture"/> 按三区处理（RATING-07），
    /// 弹窗未打开（无当前照片）或为冲突来源条目时不转发，整套手势仍由本控件消费。
    /// </summary>
    /// <param name="e">触摸事件。</param>
    private void TrackCompact(MotionEvent e)
    {
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _forwarding = false;
                _pressedSlot = -1;
                if (!_enabled) return;
                // 起手即属于弹窗预览：禁止持有滚动/翻页的祖先在拖动中抢走这次触摸。
                Parent?.RequestDisallowInterceptTouchEvent(true);
                PopupRequested?.Invoke();
                if (Popup is { IsOpen: true } popup && popup.BeginExternal(this, e)) _forwarding = true;
                Invalidate();
                return;
            case MotionEventActions.Move:
                if (_forwarding) Popup?.MoveExternal(this, e);
                return;
            case MotionEventActions.Up:
                if (_forwarding) Popup?.EndExternal(this, e);
                _forwarding = false;
                return;
            case MotionEventActions.Cancel:
            case MotionEventActions.PointerDown:
                if (_forwarding) Popup?.CancelExternal(this, e);
                _forwarding = false;
                return;
        }
    }

    /// <summary>真实鼠标/触控板悬停：展开态记录命中的槽位，紧凑态整胶囊高亮；位置变化才重绘。</summary>
    /// <param name="e">悬停事件。</param>
    /// <returns>是否消费。</returns>
    public override bool OnHoverEvent(MotionEvent? e)
    {
        if (e == null) return false;
        bool exited = e.ActionMasked == MotionEventActions.HoverExit || !_enabled;
        bool capsule = !exited && Form == RatingControlForm.Compact;
        int slot = exited || capsule ? -1 : SlotAt(e.GetX(), e.GetY());
        if (slot == _hoverSlot && capsule == _capsuleHovered) return true;
        _hoverSlot = slot;
        _capsuleHovered = capsule;
        Invalidate();
        return true;
    }

    /// <summary>触点命中的展开态槽位（0–5）；未命中或紧凑态返回 -1。</summary>
    /// <param name="x">本地横坐标（px）。</param>
    /// <param name="y">本地纵坐标（px）。</param>
    /// <returns>槽位值或 -1。</returns>
    internal int SlotAt(float x, float y)
    {
        if (Form != RatingControlForm.Expanded) return -1;
        for (int value = 0; value < RatingControlGeometry.SlotCount; value++)
        {
            var rect = SlotRectPx(value);
            if (rect.Width() > 0 && rect.Contains((int)x, (int)y)) return value;
        }
        return -1;
    }

    private void UpdateAccessibilityName()
        => ContentDescription = !_enabled
            ? Strings.Status.NoPhoto
            : _conflict
                ? Strings.Filter.RatingConflict
                : _rating <= 0 ? Strings.Rating.StateMissing : Strings.Format.StarCount(_rating);

    /// <summary>读屏：六格各为一个按钮节点，整体带 0–5 的整数范围与增减动作（RATING-07）。</summary>
    private sealed class RatingAccessibilityHelper : ExploreByTouchHelper
    {
        private readonly AndroidRatingControl _owner;

        /// <summary>绑定星级控件。</summary>
        /// <param name="owner">星级控件。</param>
        public RatingAccessibilityHelper(AndroidRatingControl owner) : base(owner) => _owner = owner;

        /// <summary>按本地像素坐标找槽位（紧凑态整胶囊算一个节点）。</summary>
        protected override int GetVirtualViewAt(float x, float y)
            => _owner.Form == RatingControlForm.Compact ? (_owner._enabled ? 0 : -1) : _owner.SlotAt(x, y);

        /// <summary>展开态列出六格；紧凑态只暴露一个代表整胶囊的可激活节点。</summary>
        protected override void GetVisibleVirtualViews(IList<Java.Lang.Integer>? virtualViewIds)
        {
            if (virtualViewIds == null) return;
            if (_owner.Form == RatingControlForm.Compact)
            {
                virtualViewIds.Add(Java.Lang.Integer.ValueOf(0));
                return;
            }
            for (int value = 0; value < RatingControlGeometry.SlotCount; value++)
                virtualViewIds.Add(Java.Lang.Integer.ValueOf(value));
        }

        /// <summary>填充名称、选中态、范围、增减动作与屏幕边界。</summary>
        protected override void OnPopulateNodeForVirtualView(int virtualViewId, AccessibilityNodeInfoCompat? node)
        {
            if (node == null) return;
            if (virtualViewId < 0 || virtualViewId >= RatingControlGeometry.SlotCount)
            {
                node.ContentDescription = "";
                node.SetBoundsInScreen(new Rect());
                return;
            }
            if (_owner.Form == RatingControlForm.Compact)
            {
                node.ContentDescription = _owner.ContentDescription;
                node.ClassName = "android.widget.Button";
                node.Focusable = true;
                node.Enabled = _owner._enabled;
                node.Clickable = _owner._enabled;
                node.VisibleToUser = true;
                if (_owner._enabled)
                {
                    node.AddAction((int)global::Android.Views.Accessibility.Action.Click);
                    node.AddAction((int)global::Android.Views.Accessibility.Action.ScrollForward);
                    node.AddAction((int)global::Android.Views.Accessibility.Action.ScrollBackward);
                }
                node.RangeInfo = AccessibilityNodeInfoCompat.RangeInfoCompat.Obtain(
                    AccessibilityNodeInfoCompat.RangeInfoCompat.RangeTypeInt, 0, 5,
                    Math.Clamp(_owner._rating, 0, 5));
                var location = new int[2];
                _owner.GetLocationOnScreen(location);
                node.SetBoundsInScreen(new Rect(location[0], location[1],
                    location[0] + _owner.Width, location[1] + _owner.Height));
                return;
            }
            node.ContentDescription = virtualViewId == 0
                ? (_owner._conflict ? Strings.Filter.RatingConflict : Strings.Rating.StateMissing)
                : Strings.Format.StarCount(virtualViewId);
            node.ClassName = "android.widget.RadioButton";
            node.Focusable = true;
            node.Enabled = _owner._enabled;
            node.Clickable = _owner._enabled;
            node.VisibleToUser = true;
            node.Selected = virtualViewId > 0 && _owner._rating == virtualViewId;
            if (_owner._enabled)
            {
                node.AddAction((int)global::Android.Views.Accessibility.Action.Click);
                node.AddAction((int)global::Android.Views.Accessibility.Action.ScrollForward);
                node.AddAction((int)global::Android.Views.Accessibility.Action.ScrollBackward);
            }
            node.RangeInfo = AccessibilityNodeInfoCompat.RangeInfoCompat.Obtain(
                AccessibilityNodeInfoCompat.RangeInfoCompat.RangeTypeInt, 0, 5, Math.Clamp(_owner._rating, 0, 5));
            var rect = _owner.SlotRectPx(virtualViewId);
            var slotLocation = new int[2];
            _owner.GetLocationOnScreen(slotLocation);
            node.SetBoundsInScreen(new Rect(slotLocation[0] + rect.Left, slotLocation[1] + rect.Top,
                slotLocation[0] + rect.Right, slotLocation[1] + rect.Bottom));
        }

        /// <summary>
        /// 读屏点按与增减：增减直接写回相邻星级；点按在紧凑态与冲突时打开星级弹窗，
        /// 展开态非冲突时写回该格（与触摸同一入口）。
        /// </summary>
        protected override bool OnPerformActionForVirtualView(int virtualViewId, int action, Bundle? arguments)
        {
            if (!_owner._enabled) return false;
            if (action == (int)global::Android.Views.Accessibility.Action.ScrollForward)
            {
                _owner.RateRequested?.Invoke(Math.Clamp(_owner._rating + 1, 0, 5));
                return true;
            }
            if (action == (int)global::Android.Views.Accessibility.Action.ScrollBackward)
            {
                _owner.RateRequested?.Invoke(Math.Clamp(_owner._rating - 1, 0, 5));
                return true;
            }
            if (action != (int)global::Android.Views.Accessibility.Action.Click) return false;
            if (_owner.Form == RatingControlForm.Compact || (virtualViewId == 0 && _owner._conflict))
            {
                _owner.PopupRequested?.Invoke();
                return true;
            }
            _owner.RateRequested?.Invoke(virtualViewId);
            return true;
        }
    }
}
