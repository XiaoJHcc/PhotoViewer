using System;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.ViewModels.Tools;

/// <summary>
/// 工具页对组合根（主屏外壳）的窄端口：当前照片/目录、评分策略与执行后的主屏刷新。
/// 由主屏组合根实现；工具页只持本接口，不持主视图模型具体类型（APP-03）。
/// </summary>
public interface IToolsHost
{
    /// <summary>当前照片变化流（工具页不主动订阅，主屏推送为准）。</summary>
    IObservable<ImageFile?> CurrentFileChanged { get; }

    /// <summary>主屏当前照片；无照片时为 null。</summary>
    ImageFile? CurrentFile { get; }

    /// <summary>主屏当前目录；单图模式为 null。</summary>
    IFolderRef? CurrentFolder { get; }

    /// <summary>当前生效的安全写入模式（星级同步执行复用）。</summary>
    bool SafeSetRating { get; }

    /// <summary>星级同步执行后刷新主屏受影响组（RSYNC-05）。</summary>
    Task RefreshAfterRatingSyncAsync(RatingSyncExecutionResult result);
}
