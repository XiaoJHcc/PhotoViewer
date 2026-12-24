using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>
/// 适应态单指轻扫翻页判定（INPUT-06）：四端触屏宿主共用同一阈值、主轴占优比与末速度反向取消口径。
/// 同时支持横向（左滑下一张、右滑上一张）与纵向（上滑下一张、下滑上一张），斜向拖动不触发。
/// </summary>
public static class PhotoSwipeGesture
{
    /// <summary>主轴位移阈值（逻辑点/dp，从落指点起算，<c>image.swipe.threshold</c>）。</summary>
    public const double Threshold = DesignTokens.ImageSwipeThreshold;

    /// <summary>主轴相对另一轴的最小倍数（<c>image.swipe.dominance</c>），过滤斜向拖动。</summary>
    public const double Dominance = DesignTokens.ImageSwipeDominance;

    /// <summary>判定“明显反向折返”的最小末速度（点/秒）；低于该值的微抖动不误取消已达阈值的轻扫。</summary>
    public const double ReversalVelocityThreshold = 50;

    /// <summary>
    /// 评估一次适应态单指轻扫：返回 <c>+1</c>（下一张）、<c>-1</c>（上一张）或 <c>0</c>（不翻页）。
    /// </summary>
    /// <param name="dx">水平总位移（点/dp，右正，从落指点起算）。</param>
    /// <param name="dy">纵向总位移（点/dp，下正，从落指点起算）。</param>
    /// <param name="velocityX">抬手水平末速度（点/秒，右正；不可得时传 0）。</param>
    /// <param name="velocityY">抬手纵向末速度（点/秒，下正；不可得时传 0）。</param>
    /// <returns>翻页方向：-1 上一张、+1 下一张、0 不触发。</returns>
    public static int Evaluate(double dx, double dy, double velocityX = 0, double velocityY = 0)
    {
        double absX = Math.Abs(dx);
        double absY = Math.Abs(dy);
        if (absX >= Threshold && absX >= absY * Dominance)
        {
            if (IsReversed(dx, velocityX)) return 0;
            return dx < 0 ? 1 : -1;
        }
        if (absY >= Threshold && absY >= absX * Dominance)
        {
            if (IsReversed(dy, velocityY)) return 0;
            return dy < 0 ? 1 : -1;
        }
        return 0;
    }

    private static bool IsReversed(double displacement, double velocity)
        => Math.Abs(velocity) >= ReversalVelocityThreshold && Math.Sign(velocity) != Math.Sign(displacement);
}
