namespace PhotoViewer.Shared;

/// <summary>
/// GPU 最近纹理缓存窗口：非当前纹理覆盖前后各 3 张，连同当前图共 7 份（CACHE-08）。
/// 四端渲染宿主共用本表，显存字节上限与受压修剪仍由各宿主按平台能力处理。
/// </summary>
public static class TextureCacheGeometry
{
    /// <summary>当前图两侧各自保留的最近纹理张数。</summary>
    public const int WindowRadius = 3;

    /// <summary>最近纹理总份数：当前 + 前后各 <see cref="WindowRadius"/> 张。</summary>
    public const int RecentCapacity = 2 * WindowRadius + 1;
}
