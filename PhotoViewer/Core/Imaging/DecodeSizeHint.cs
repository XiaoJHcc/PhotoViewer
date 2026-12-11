namespace PhotoViewer.Core.Imaging;

/// <summary>
/// 解码尺寸档提示:Full = 全分辨率;Proxy = 适应区目标 (代理图按该框适配源图显示朝向,不放大源图)。
/// 旧的长边上限口径继续兼容，由 <see cref="ProxyTo"/> 构造。
/// </summary>
public readonly record struct DecodeSizeHint(ImageSizeClass Class, int MaxLongEdge, ProxyFitBox FitBox = default)
{
    /// <summary>全分辨率。</summary>
    public static readonly DecodeSizeHint Full = new(ImageSizeClass.Full, 0);

    /// <summary>代理图:长边上限像素（兼容旧口径）。</summary>
    public static DecodeSizeHint ProxyTo(int maxLongEdge) => new(ImageSizeClass.Proxy, maxLongEdge);

    /// <summary>代理图:按适应区像素框适配源图显示朝向。</summary>
    public static DecodeSizeHint ProxyFit(ProxyFitBox box) => new(ImageSizeClass.Proxy, 0, box);

    /// <summary>代理图:按适应区宽高适配源图显示朝向。</summary>
    public static DecodeSizeHint ProxyFit(int width, int height) => ProxyFit(new ProxyFitBox(width, height));

    /// <summary>把尺寸档提示归一成解码目标；无有效代理目标时退化为全分辨率。</summary>
    public ProxyDecodeTarget ToDecodeTarget()
        => Class != ImageSizeClass.Proxy
            ? ProxyDecodeTarget.Full
            : FitBox.IsValid
                ? ProxyDecodeTarget.Fit(FitBox)
                : MaxLongEdge > 0
                    ? ProxyDecodeTarget.LongEdge(MaxLongEdge)
                    : ProxyDecodeTarget.Full;
}
