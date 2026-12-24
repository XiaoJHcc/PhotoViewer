namespace PhotoViewer.Shared;

/// <summary>
/// 触控板适应态双指轻扫翻页会话（INPUT-03/06）：
/// 支持两种平台输入形态，均保证一次手势至多翻一张且不把惯性阶段当作连续翻页：
/// <list type="bullet">
/// <item>显式阶段模式（macOS <c>NSEvent.Phase</c>）：<see cref="Begin"/> → <see cref="Feed"/> → <see cref="End"/> / <see cref="Cancel"/>，
/// 忽略惯性阶段，抬手时交 <see cref="PhotoSwipeGesture.Evaluate"/> 判定（含反向折返取消）；</item>
/// <item>流式锁存模式（Windows 精准触控板滚轮 / Web）：<see cref="FeedStream"/> 累积位移，
/// 越过阈值即触发一次并锁存，惯性阶段持续刷新活跃时间而不重复翻页，空闲超过 <see cref="StreamIdleSeconds"/> 后复位。</item>
/// </list>
/// </summary>
public sealed class TrackpadSwipeSession
{
    /// <summary>流式模式判定一次手势（含惯性尾巴）结束的空闲间隔（秒）。</summary>
    public const double StreamIdleSeconds = 0.25;

    private bool _phaseActive;
    private bool _phaseStartedFit;
    private double _phaseTotalX;
    private double _phaseTotalY;
    private double _phaseLastVx;
    private double _phaseLastVy;

    private double _streamTotalX;
    private double _streamTotalY;
    private double _streamLastTime = double.NegativeInfinity;
    private bool _streamLatched;

    /// <summary>显式阶段模式：手势开始时记录是否处于适应态；放大态起手整轮不翻页。</summary>
    /// <param name="isFit">手势开始时主图是否处于适应态。</param>
    public void Begin(bool isFit)
    {
        _phaseActive = isFit;
        _phaseStartedFit = isFit;
        _phaseTotalX = 0;
        _phaseTotalY = 0;
        _phaseLastVx = 0;
        _phaseLastVy = 0;
    }

    /// <summary>显式阶段模式：喂入非惯性阶段的一次内容位移增量（右正、下正，逻辑点）。</summary>
    /// <param name="dx">水平增量（右正；左滑下一张为负）。</param>
    /// <param name="dy">纵向增量（下正；上滑下一张为负）。</param>
    /// <param name="dtSeconds">距上一事件的间隔（秒；不可得时传 0）。</param>
    public void Feed(double dx, double dy, double dtSeconds = 0)
    {
        if (!_phaseActive) return;
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) return;
        _phaseTotalX += dx;
        _phaseTotalY += dy;
        if (dtSeconds > 1e-4)
        {
            _phaseLastVx = dx / dtSeconds;
            _phaseLastVy = dy / dtSeconds;
        }
        else
        {
            if (Math.Abs(dx) > 0.5) _phaseLastVx = Math.Sign(dx) * PhotoSwipeGesture.ReversalVelocityThreshold;
            if (Math.Abs(dy) > 0.5) _phaseLastVy = Math.Sign(dy) * PhotoSwipeGesture.ReversalVelocityThreshold;
        }
    }

    /// <summary>显式阶段模式：手势结束，按共享 <see cref="PhotoSwipeGesture"/> 判定并返回 -1 / 0 / +1，随后复位。</summary>
    /// <param name="isStillFit">结束时主图是否仍处于适应态。</param>
    /// <returns>翻页方向：-1 上一张、+1 下一张、0 不触发。</returns>
    public int End(bool isStillFit = true)
    {
        if (!_phaseActive || !_phaseStartedFit || !isStillFit)
        {
            Cancel();
            return 0;
        }

        int direction = PhotoSwipeGesture.Evaluate(_phaseTotalX, _phaseTotalY, _phaseLastVx, _phaseLastVy);
        Cancel();
        return direction;
    }

    /// <summary>取消并复位阶段与流式状态（如缩放、切图或离开适应态）。</summary>
    public void Cancel()
    {
        _phaseActive = false;
        _phaseStartedFit = false;
        _phaseTotalX = 0;
        _phaseTotalY = 0;
        _phaseLastVx = 0;
        _phaseLastVy = 0;
        _streamTotalX = 0;
        _streamTotalY = 0;
        _streamLastTime = double.NegativeInfinity;
        _streamLatched = false;
    }

    /// <summary>
    /// 流式锁存模式：喂入一次精确滚动内容位移（右正、下正，逻辑点）。
    /// 同一手势内跨过阈值立即触发一次并锁存，后续惯性事件持续刷新活跃时间而不重复翻页；
    /// 空闲超过 <see cref="StreamIdleSeconds"/> 后复位以接收下一次轻扫。
    /// </summary>
    /// <param name="dx">水平内容位移增量（右正；左滑下一张为负）。</param>
    /// <param name="dy">纵向内容位移增量（下正；上滑下一张为负）。</param>
    /// <param name="timestampSeconds">单调时钟秒数。</param>
    /// <param name="isFit">当前是否处于适应态；非适应态清零并锁存直至空闲。</param>
    /// <returns>翻页方向：-1 上一张、+1 下一张、0 不触发。</returns>
    public int FeedStream(double dx, double dy, double timestampSeconds, bool isFit)
    {
        if (timestampSeconds - _streamLastTime > StreamIdleSeconds)
        {
            _streamTotalX = 0;
            _streamTotalY = 0;
            _streamLatched = false;
        }
        _streamLastTime = timestampSeconds;

        if (!isFit)
        {
            _streamTotalX = 0;
            _streamTotalY = 0;
            _streamLatched = true;
            return 0;
        }

        if (_streamLatched) return 0;

        _streamTotalX += dx;
        _streamTotalY += dy;
        int direction = PhotoSwipeGesture.Evaluate(_streamTotalX, _streamTotalY);
        if (direction != 0)
        {
            _streamLatched = true;
            _streamTotalX = 0;
            _streamTotalY = 0;
        }
        return direction;
    }
}

/// <summary>
/// 修饰键 + 精确滚动（触控板）防爆处理（INPUT-04）：
/// 绑定比例缩放命令时输出连续倍率因子（锚定指针），绑定其他命令时按步长累积触发，
/// 避免高频精确滚动逐帧重复触发离散命令。
/// </summary>
public sealed class ModifierWheelAccumulator
{
    /// <summary>绑定非缩放命令时每触发一次所需的精确滚动累积量（点，与 Web 统一）。</summary>
    public const double StepThreshold = 120.0;

    /// <summary>精确滚动或触控板捏合转换为连续缩放倍率的指数系数（<c>exp(delta * ContinuousZoomFactor)</c>）。</summary>
    public const double ContinuousZoomFactor = 0.008;

    /// <summary>单次事件连续缩放倍率的安全下限。</summary>
    public const double MinStepZoom = 0.5;

    /// <summary>单次事件连续缩放倍率的安全上限。</summary>
    public const double MaxStepZoom = 2.0;

    /// <summary>超过该空闲间隔（秒）清空未满一步的累积余量。</summary>
    public const double IdleResetSeconds = 0.25;

    private string? _command;
    private double _accumulated;
    private double _lastTime = double.NegativeInfinity;

    /// <summary>把带方向的精确滚动增量换算为连续缩放因子（正值放大、负值缩小）。</summary>
    /// <param name="signedDelta">带方向增量（点）。</param>
    /// <returns>钳制在安全区间内的连续缩放因子。</returns>
    public static double ContinuousZoomRatio(double signedDelta)
        => Math.Clamp(Math.Exp(signedDelta * ContinuousZoomFactor), MinStepZoom, MaxStepZoom);

    /// <summary>把一次精确滚动增量累积到指定命令，返回本次应执行的次数。</summary>
    /// <param name="command">绑定的命令标识。</param>
    /// <param name="absDelta">本次增量绝对值（点）。</param>
    /// <param name="timestampSeconds">单调时钟秒数。</param>
    /// <param name="repeatable">命令是否可重复执行。</param>
    /// <returns>本次应执行的命令次数（0 或正整数）。</returns>
    public int ConsumeSteps(string command, double absDelta, double timestampSeconds, bool repeatable)
    {
        if (absDelta <= 0) return 0;
        if (!string.Equals(_command, command, StringComparison.Ordinal)
            || timestampSeconds - _lastTime > IdleResetSeconds)
        {
            _command = command;
            _accumulated = 0;
        }
        _lastTime = timestampSeconds;
        _accumulated += absDelta;
        int steps = (int)Math.Floor(_accumulated / StepThreshold);
        if (steps <= 0) return 0;
        _accumulated -= steps * StepThreshold;
        return repeatable ? Math.Min(steps, 3) : 1;
    }

    /// <summary>清空累积状态。</summary>
    public void Reset()
    {
        _command = null;
        _accumulated = 0;
        _lastTime = double.NegativeInfinity;
    }
}
