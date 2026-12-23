using System;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Google.Android.Material.Button;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 三套 Fluent 字形控件共用的绘制辅助：统一画笔字号/字体、图标槽边长与字形居中入口，
/// 各控件只保留自己的布局、状态与验收读取。
/// </summary>
internal static class AndroidGlyphPainter
{
    /// <summary>建一把按令牌字号设置的 Fluent 字形画笔（字号为精确浮点像素，不随槽位缩放）。</summary>
    internal static Paint CreatePaint(Context context, Color color, double sizeDp, bool solid = false)
    {
        var paint = AndroidUiTheme.Paint(color);
        paint.TextSize = AndroidUiTheme.Dp(context, sizeDp);
        var typeface = solid ? AndroidUiTheme.IconSolidTypeface(context) : AndroidUiTheme.IconTypeface(context);
        if (typeface != null) paint.SetTypeface(typeface);
        return paint;
    }

    /// <summary>按字号或专用槽位令牌求图标槽像素边长。</summary>
    internal static int ResolveSlotPx(Context context, double sizeDp, double? slotDp)
        => slotDp is { } slot
            ? AndroidUiTheme.IconSlotPx(context, slot)
            : AndroidUiTheme.GlyphSlotPx(context, sizeDp);

    /// <summary>按字体单元中心绘制字形（与 <see cref="AndroidUiTheme.DrawGlyphCentered"/> 同口径）。</summary>
    internal static void DrawGlyph(Canvas canvas, string glyph, Paint paint, float centerX, float centerY)
        => AndroidUiTheme.DrawGlyphCentered(canvas, glyph, paint, centerX, centerY);
}

/// <summary>
/// Fluent UI System Icons 字形图标：按字体单元中心（原生 advance/基线）在自身布局边界内居中，可作为
/// <see cref="MaterialButton"/> 的图标槽。
/// 布局边界与字号解耦：字号永远取令牌的精确浮点像素，边界只决定占位与绘制中心，绝不反向缩放字形；
/// 字形超出边界时由宿主按钮/分段的完整矩形裁切。着色取 Material 的 <c>iconTint</c>（含禁用态）。
/// </summary>
internal sealed class AndroidGlyphDrawable : Drawable
{
    private readonly string _glyph;
    private readonly Paint _glyphPaint;
    private readonly int _slot;
    private readonly bool _solid;
    private readonly View? _clipTo;
    private ColorStateList? _tint;
    private int _alpha = 255;

    /// <summary>建一个字形图标。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="glyph">Fluent UI System Icons 字形。</param>
    /// <param name="solid">是否取实心图标字体。</param>
    /// <param name="sizeDp">字形字号（dp 令牌），画笔字号取它的精确浮点像素值，不随槽位变化。</param>
    /// <param name="slotDp">
    /// 布局槽边长（dp 令牌）：<see langword="null"/> 时取字号对应的 1.2em 排版框加光栅余量，
    /// 保证字形完整落在槽内；有专用槽位令牌（如菜单图标、设置命令图标）时传该令牌。
    /// </param>
    /// <param name="clipTo">绘制时的裁切上下文（宿主按钮或分段），字形溢出图标槽时仍被控件矩形裁切。</param>
    public AndroidGlyphDrawable(Context context, string glyph, bool solid = false,
        double sizeDp = DesignTokens.ToolbarCommandGlyphFontSize, double? slotDp = null, View? clipTo = null)
    {
        _glyph = glyph;
        _solid = solid;
        _clipTo = clipTo;
        _slot = AndroidGlyphPainter.ResolveSlotPx(context, sizeDp, slotDp);
        _glyphPaint = AndroidGlyphPainter.CreatePaint(context, Color.White, sizeDp, solid);
    }

    /// <summary>字形文本（验收读取）。</summary>
    internal string Glyph => _glyph;

    /// <summary>是否使用实心图标字体（验收读取）。</summary>
    internal bool SolidGlyph => _solid;

    /// <summary>字形字号（px，验收读取）：恒为令牌 dp 的精确浮点像素，不因槽位变小而缩小。</summary>
    internal float FontSizePx => _glyphPaint.TextSize;

    /// <summary>布局槽边长（px）：图标占位与绘制中心由它给出，与字号无关。</summary>
    internal int SlotPx => _slot;

    /// <summary>固有边长（px）：等于布局槽，按钮按它占位。</summary>
    public override int IntrinsicWidth => _slot;

    /// <summary>固有边长（px）。</summary>
    public override int IntrinsicHeight => _slot;

    /// <summary>图标是否随状态变色（禁用只降内容强调）。</summary>
    public override bool IsStateful => _tint?.IsStateful == true;

    /// <summary>半透明像素：字形边缘需要抗锯齿混合。</summary>
    public override int Opacity => (int)Format.Translucent;

    /// <summary>外部透明度（图标槽动画等）与状态色 alpha 相乘后绘制。</summary>
    /// <param name="alpha">0–255。</param>
    public override void SetAlpha(int alpha)
    {
        if (_alpha == alpha) return;
        _alpha = alpha;
        InvalidateSelf();
    }

    /// <summary>颜色滤镜直接作用于字形画笔。</summary>
    /// <param name="colorFilter">滤镜。</param>
    public override void SetColorFilter(ColorFilter? colorFilter) => _glyphPaint.SetColorFilter(colorFilter);

    /// <summary>Material 的 <c>iconTint</c> 着色入口。</summary>
    /// <param name="tint">图标状态色。</param>
    public override void SetTintList(ColorStateList? tint)
    {
        _tint = tint;
        InvalidateSelf();
    }

    /// <summary>状态变化（启用/禁用、按下、悬停）后按状态色重绘。</summary>
    /// <param name="state">当前 Drawable 状态。</param>
    /// <returns>是否重绘。</returns>
    protected override bool OnStateChange(int[] state)
    {
        if (_tint == null) return false;
        InvalidateSelf();
        return true;
    }

    /// <summary>
    /// 在自身布局边界中心按字体单元中心绘制字形。
    /// 裁切上下文取宿主按钮/分段的完整矩形：字形比图标槽宽时仍完整落在控件内，不会被槽位边界截断。
    /// </summary>
    /// <param name="canvas">画布。</param>
    public override void Draw(Canvas canvas)
    {
        var bounds = Bounds;
        if (string.IsNullOrEmpty(_glyph) || bounds.Width() <= 0 || bounds.Height() <= 0) return;
        int color = _tint?.GetColorForState(GetState(), Color.White) ?? Color.White.ToArgb();
        int alpha = Color.GetAlphaComponent(color) * _alpha / 255;
        _glyphPaint.Color = new Color(color);
        _glyphPaint.Alpha = alpha;
        int save = -1;
        if (_clipTo is { Width: > 0, Height: > 0 } clip)
        {
            save = canvas.Save();
            canvas.ClipRect(0, 0, clip.Width, clip.Height);
        }
        AndroidGlyphPainter.DrawGlyph(canvas, _glyph, _glyphPaint, bounds.ExactCenterX(), bounds.ExactCenterY());
        if (save >= 0) canvas.RestoreToCount(save);
    }

}

/// <summary>
/// 纯绘制图标视图：按字体排版框中心把 Fluent UI System Icons 字形落在显式图标槽里。
/// 图标槽（布局占位）与字号分离：字号恒为令牌 dp 的精确像素，不随系统文字缩放；
/// 槽位由令牌或 1.2em 排版框给出，字形因此不会被文本 advance 撑宽、换行或被窄槽裁切。
/// 字形是 PUA 码位，只用于绘制，不进入读屏。
/// </summary>
internal sealed class AndroidGlyphView : View
{
    private readonly Paint _paint;
    private readonly string _glyph;
    private readonly int _slot;

    /// <summary>建一个图标槽视图。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="glyph">Fluent UI System Icons 字形。</param>
    /// <param name="sizeDp">字号（dp 令牌）。</param>
    /// <param name="color">字形颜色。</param>
    /// <param name="slotDp">图标槽边长（dp 令牌）；null 时取字号对应的 1.2em 排版框加光栅余量。</param>
    internal AndroidGlyphView(Context context, string glyph, double sizeDp, Color color, double? slotDp = null)
        : base(context)
    {
        _glyph = glyph;
        _paint = AndroidGlyphPainter.CreatePaint(context, color, sizeDp);
        _slot = AndroidGlyphPainter.ResolveSlotPx(context, sizeDp, slotDp);
        ImportantForAccessibility = ImportantForAccessibility.No;
        SetWillNotDraw(false);
    }

    /// <summary>当前绘制字形（验收读取）。</summary>
    internal string Symbol => _glyph;

    /// <summary>字号（px，验收读取）。</summary>
    internal float FontSizePx => _paint.TextSize;

    /// <summary>图标槽边长（px，验收读取）。</summary>
    internal int SlotPx => _slot;

    /// <summary>给字形画笔挂上受控着色器（流光等效果）；传 null 清除。</summary>
    /// <param name="shader">着色器，null 表示回到纯色绘制。</param>
    internal void SetPaintShader(Shader? shader)
    {
        _paint.SetShader(shader);
        Invalidate();
    }

    /// <summary>着色器矩阵或进度变化后重绘字形。</summary>
    internal void InvalidateGlyph() => Invalidate();

    /// <summary>按图标槽给定固有尺寸，容器可按更宽的行几何拉伸而不影响字形的中心落位。</summary>
    /// <param name="widthMeasureSpec">宽约束。</param>
    /// <param name="heightMeasureSpec">高约束。</param>
    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        SetMeasuredDimension(ResolveSize(_slot, widthMeasureSpec), ResolveSize(_slot, heightMeasureSpec));
    }

    /// <summary>按排版框中心绘制字形。</summary>
    /// <param name="canvas">画布。</param>
    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        AndroidGlyphPainter.DrawGlyph(canvas, _glyph, _paint, Width / 2f, Height / 2f);
    }
}

/// <summary>
/// 设置页控制栏功能行的命令图标（SETTINGS-01 / TOOLBAR-04）：与控制栏同一命令语义与字号。
/// 评分快捷命令 1–5 复用数字圆、0 为清零叉，所有命令统一画 Fluent Regular 单字形。
/// 字形是 PUA 码位，只用于绘制，不进入读屏。
/// </summary>
internal sealed class AndroidCommandIconView : View
{
    /// <summary>图标尺寸（dp），与控制栏命令字形同源，不随系统文字缩放。</summary>
    internal const double GlyphSizeDp = DesignTokens.ToolbarCommandGlyphFontSize;

    /// <summary>图标槽边长（dp）：独立于字号的布局令牌，容纳 1.2em 排版框内的全部墨迹。</summary>
    internal const double SlotSizeDp = DesignTokens.SettingsMobileCommandIconSlotSize;

    private readonly Paint _glyph;
    private string _text = string.Empty;

    /// <summary>建立图标视图。</summary>
    /// <param name="context">宿主上下文。</param>
    internal AndroidCommandIconView(Context context) : base(context)
    {
        _glyph = AndroidGlyphPainter.CreatePaint(context, AndroidUiTheme.TextPrimary, GlyphSizeDp);
        _glyph.TextAlign = Paint.Align.Center;
        // 图标只是命令名的附属符号：读屏只念整行名称，不朗读 PUA 字形。
        ImportantForAccessibility = ImportantForAccessibility.No;
        SetWillNotDraw(false);
    }

    /// <summary>当前绘制字形（验收：与控制栏语义比对）。</summary>
    internal string Symbol => _text;
    /// <summary>字形尺寸（dp）。</summary>
    internal double FontSizeDp => GlyphSizeDp;
    /// <summary>字形实际像素尺寸（验收：应等于 18dp 的像素值，不被二次缩放）。</summary>
    internal float GlyphTextSizePx => _glyph.TextSize;
    /// <summary>图标槽边长（px，验收读取）：取槽位令牌而非字形尺寸。</summary>
    internal int SlotPx => AndroidUiTheme.IconSlotPx(Context!, SlotSizeDp);

    /// <summary>
    /// 绑定命令图标：所有命令（含评分快捷命令 0–5）统一按命令 ID 查共享语义清单。
    /// </summary>
    /// <param name="command">命令 id。</param>
    internal void Show(string? command)
    {
        _text = string.IsNullOrEmpty(command) ? string.Empty : AndroidIcons.ForCommand(command);
        Visibility = string.IsNullOrEmpty(_text) ? ViewStates.Gone : ViewStates.Visible;
        RequestLayout();
        Invalidate();
    }

    /// <summary>
    /// 图标槽取共享的独立槽位令牌（24dp），不按字体 advance 量测：随包 Fluent 的 advance 是 1.2em 方形单元
    /// （字形居中、留白对称），按 advance 量测会把槽位与「勾选 → 图标 → 命令名」的视觉间距一起推宽；
    /// 槽位令牌大于字形墨迹（18dp 字号下最大约 20.2dp），字形按排版框中心落在槽内、不被裁切也不缩放。
    /// </summary>
    /// <param name="widthMeasureSpec">宽约束。</param>
    /// <param name="heightMeasureSpec">高约束。</param>
    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        int slot = AndroidUiTheme.IconSlotPx(Context!, SlotSizeDp);
        SetMeasuredDimension(ResolveSize(slot, widthMeasureSpec), ResolveSize(slot, heightMeasureSpec));
    }

    /// <summary>按字体单元中心绘制字形。</summary>
    /// <param name="canvas">画布。</param>
    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (string.IsNullOrEmpty(_text)) return;
        AndroidGlyphPainter.DrawGlyph(canvas, _text, _glyph, Width / 2f, Height / 2f);
    }
}
