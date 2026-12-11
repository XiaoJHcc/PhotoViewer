using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Library;

namespace PhotoViewer.Core.Image;

/// <summary>
/// 预取只读浏览端口：向 <see cref="BitmapPrefetcher"/> 投影当前照片、可见列表快照、
/// 翻页方向与分析栏可见性，不暴露任何 ViewModel 类型（<c>CACHE-06</c>、<c>ARCH-01</c>）。
/// 由 B3 编排层实现，随预取器构造注入。
/// </summary>
public interface IPrefetchBrowseSource
{
    /// <summary>当前展示的照片；无当前照片时为 null。</summary>
    ImageFile? CurrentFile { get; }

    /// <summary>
    /// 当前筛选排序结果的只读列表。列表只整体替换、不原地修改，
    /// 返回的是当前原子替换列表的引用；后续变化以新列表替换，已取得的引用保持不变。
    /// </summary>
    IReadOnlyList<ImageFile> GetVisibleFiles();

    /// <summary>最近一次切图的翻页方向（正=向后翻，负=向前翻）；无历史时为正向。</summary>
    int FlipDirection { get; }

    /// <summary>分析栏当前是否可见（决定是否为邻居预热分析缓存）。</summary>
    bool IsAnalysisViewVisible { get; }
}

/// <summary>
/// 预取设置只读端口：预取窗口份数、滚动预载份数与防抖延时、后台预载并发，
/// 以及并发上限变化通知。由 B3 编排层适配 <c>SettingsViewModel</c>（<c>CACHE-06</c>）。
/// </summary>
public interface IPrefetchSettingsSource
{
    /// <summary>设置的原生预载线程上限，决定后台解码并发。</summary>
    int NativePreloadParallelism { get; }

    /// <summary>方向上的邻居预载份数。</summary>
    int PreloadForwardCount { get; }

    /// <summary>反方向的邻居预载份数。</summary>
    int PreloadBackwardCount { get; }

    /// <summary>滚动停止后可见区中心预载的份数；0 表示关闭。</summary>
    int VisibleCenterPreloadCount { get; }

    /// <summary>滚动停止到开始预载的防抖延时（毫秒）。</summary>
    int VisibleCenterDelayMs { get; }

    /// <summary><see cref="NativePreloadParallelism"/> 变化时在新值生效后通知。</summary>
    event Action<int>? NativePreloadParallelismChanged;
}

/// <summary>
/// 分析预热端口：为单张邻居按需预热分析栏缓存（读库 + 派生层现算 + 落缓存）。
/// 实现方保留既有异常/取消语义，预取器只负责在分析栏可见时触发（<c>CACHE-06</c>）。
/// </summary>
public interface IPrefetchAnalysisPrewarmer
{
    /// <summary>预热单张照片的分析结果；取消与失败按实现方既有语义静默跳过。</summary>
    /// <param name="file">待预热的照片。</param>
    /// <param name="cancellationToken">本轮预取令牌。</param>
    Task PrewarmAsync(ImageFile file, CancellationToken cancellationToken);
}
