namespace PhotoViewer.Core.Imaging;

/// <summary>
/// 代理适应区像素框：主图适应区（扣除栏位内边距）的物理像素宽高。
/// 代理目标按每张照片的显示朝向把该框等比适配到源图，不放大源图；
/// 框本身只描述"多大区域"，不含方向与缩放。
/// </summary>
public readonly record struct ProxyFitBox(int Width, int Height)
{
    /// <summary>未知或无效的适应区（宽高任一不为正）。</summary>
    public static readonly ProxyFitBox Empty = default;

    /// <summary>宽高都为正时有效。</summary>
    public bool IsValid => Width > 0 && Height > 0;

    /// <summary>长边像素；无效框为 0。</summary>
    public int LongEdge => IsValid ? Math.Max(Width, Height) : 0;

    /// <summary>
    /// 该框按 3:2 横图与 2:3 竖图适配时的最大像素数（两种朝向取较大者），
    /// 用于设置页适屏估算与解码准入；封顶 3300 万像素。无效框返回 0。
    /// </summary>
    public long Estimate3By2Pixels()
    {
        if (!IsValid) return 0;
        double s = Math.Max(Math.Min(Width / 3.0, Height / 2.0), Math.Min(Width / 2.0, Height / 3.0));
        return Math.Min(Math.Max(1L, (long)Math.Ceiling(s * s * 6.0)), 33_000_000L);
    }

    /// <summary>
    /// 按源图显示朝向（EXIF 方向 ≥5 时宽高互换）把框等比适配到源图，返回解码目标长边像素；
    /// 源图已在框内（无需缩小）或框/源尺寸无效时返回 null。
    /// </summary>
    /// <param name="sourceWidth">源像素宽（未应用方向）。</param>
    /// <param name="sourceHeight">源像素高（未应用方向）。</param>
    /// <param name="orientation">EXIF 方向码。</param>
    public int? ResolveMaxLongEdge(int sourceWidth, int sourceHeight, int orientation = 1)
    {
        if (!IsValid || sourceWidth < 1 || sourceHeight < 1) return null;
        int dispW = orientation >= 5 ? sourceHeight : sourceWidth;
        int dispH = orientation >= 5 ? sourceWidth : sourceHeight;
        double scale = Math.Min((double)Width / dispW, (double)Height / dispH);
        if (scale >= 1.0) return null;
        return Math.Max(1, (int)Math.Round(Math.Max(sourceWidth, sourceHeight) * scale));
    }
}

/// <summary>
/// 代理解码目标：全分辨率、长边上限或适应区像素框三选一。
/// 适应区优先于长边上限；全分辨率由 <see cref="IsFull"/> 判定。
/// </summary>
public readonly record struct ProxyDecodeTarget(int MaxLongEdge, ProxyFitBox FitBox)
{
    /// <summary>全分辨率（不缩小）。</summary>
    public static readonly ProxyDecodeTarget Full = default;

    /// <summary>是否带有效适应区框。</summary>
    public bool HasFitBox => FitBox.IsValid;

    /// <summary>是否全分辨率：既无适应区框也无长边上限。</summary>
    public bool IsFull => !HasFitBox && MaxLongEdge <= 0;

    /// <summary>
    /// 只接受单值长边上限的解码门面（HEIF/RAW 回落）可用的回退值：有适应区取框的长边，
    /// 否则取长边上限；全分辨率返回 null。
    /// </summary>
    public int? FallbackMaxLongEdge => HasFitBox ? FitBox.LongEdge : (MaxLongEdge > 0 ? MaxLongEdge : null);

    /// <summary>按长边上限构造目标。</summary>
    public static ProxyDecodeTarget LongEdge(int maxLongEdge) => new(maxLongEdge, default);

    /// <summary>按适应区像素框适配。</summary>
    public static ProxyDecodeTarget Fit(ProxyFitBox box) => new(0, box);

    /// <summary>按宽高构造适应区像素框并适配。</summary>
    public static ProxyDecodeTarget Fit(int width, int height) => new(0, new ProxyFitBox(width, height));

    /// <summary>
    /// 按源图显示朝向解析本次实际需要的解码长边：适应区优先，其次长边上限；
    /// null 表示源图已在目标内，无需缩小。
    /// </summary>
    public int? ResolveMaxLongEdge(int sourceWidth, int sourceHeight, int orientation = 1)
    {
        if (HasFitBox) return FitBox.ResolveMaxLongEdge(sourceWidth, sourceHeight, orientation);
        if (MaxLongEdge > 0)
            return Math.Max(sourceWidth, sourceHeight) <= MaxLongEdge ? null : MaxLongEdge;
        return null;
    }
}
