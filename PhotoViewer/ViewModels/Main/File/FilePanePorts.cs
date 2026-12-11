using System;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.ViewModels.Main.File;

/// <summary>
/// 文件栏子视图模型对组合根（主屏外壳）的窄端口：布局、设置、当前照片与展示副作用。
/// 由主屏组合根实现；子视图模型只持本接口，不持主视图模型具体类型（APP-03）。
/// </summary>
public interface IFilePaneHost
{
    /// <summary>布局方向变化流（行/列）。</summary>
    IObservable<bool> IsRowLayoutChanged { get; }

    /// <summary>当前照片变化流（主图切换的唯一来源）。</summary>
    IObservable<ImageFile?> CurrentFileChanged { get; }

    /// <summary>文件栏显隐变化流（相似面板可见性判据之一）。</summary>
    IObservable<bool> ThumbnailViewVisibilityChanged { get; }

    /// <summary>当前布局是否为行布局（分栏位于上下）。</summary>
    bool IsRowLayout { get; }

    /// <summary>文件栏是否可见。</summary>
    bool IsThumbnailViewVisible { get; }

    /// <summary>分析栏是否可见（预取投影读取）。</summary>
    bool IsAnalysisViewVisible { get; }

    /// <summary>当前照片；赋值即切换主图。</summary>
    ImageFile? CurrentFile { get; set; }

    /// <summary>设置视图模型（展示开关、筛选与投影参数的唯一来源）。</summary>
    SettingsViewModel Settings { get; }

    /// <summary>存储访问会话工厂（相似面板批量索引的目录租赁）。</summary>
    IStorageAccessSessionFactory StorageAccess { get; }

    /// <summary>切换当前照片但保留缩略图列表的锚点高亮。</summary>
    void SetCurrentImageKeepAnchor(ImageFile? file);
}

/// <summary>
/// 文件源只读端口：由 <see cref="FolderViewModel"/> 实现，供文件栏子视图模型订阅目录事件与提交后的快照。
/// </summary>
public interface IFolderSource
{
    /// <summary>目录名变化流（单图模式为文件名）。</summary>
    IObservable<string> FolderNameChanged { get; }

    /// <summary>卡片星级就绪态变化流。</summary>
    IObservable<bool> RatingsLoadedChanged { get; }

    /// <summary>当前目录名；单图模式为文件名。</summary>
    string FolderName { get; }

    /// <summary>当前快照的卡片星级是否已就绪。</summary>
    bool AreRatingsLoaded { get; }

    /// <summary>当前已提交目录是否不可访问（STATE-05）。</summary>
    bool IsFolderUnavailable { get; }

    /// <summary>当前已提交快照（未筛选、未排序）。</summary>
    IReadOnlyList<ImageFile> AllFiles { get; }

    /// <summary>当前已提交目录；单图模式为 null。</summary>
    IFolderRef? CurrentFolder { get; }

    /// <summary>当前目录访问令牌；目录不可用、换目录或释放即取消。</summary>
    CancellationToken FolderAccessToken { get; }

    /// <summary>原始文件集合发生变化（新增/清空/重载）。</summary>
    event Action? AllFilesChanged;

    /// <summary>请求视图滚动到当前文件。</summary>
    event Action? ScrollToCurrentRequested;

    /// <summary>请求优先加载某张图的缩略图。</summary>
    event Action<ImageFile>? PriorityThumbnailRequested;

    /// <summary>把尚未开跑的后台元数据读取重排为当前图 → 可见胶片窗 → 其余。</summary>
    void PrioritizeBackgroundMetadata(ImageFile? current, IReadOnlyList<ImageFile> visibleWindow);
}
