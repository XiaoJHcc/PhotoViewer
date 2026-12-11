using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.ViewModels.Main;

/// <summary>
/// 文件源视图模型对组合根（主屏外壳）的窄端口：当前照片、设置、投影与副作用。
/// 由 <see cref="MainViewModel"/> 实现；文件源只持本接口，不持主视图模型的业务成员（APP-03）。
/// </summary>
internal interface IFolderHost
{
    /// <summary>当前照片；赋值即切换主图。</summary>
    ImageFile? CurrentFile { get; set; }

    /// <summary>设置视图模型（格式规则、同名合并与筛选参数）。</summary>
    SettingsViewModel Settings { get; }

    /// <summary>存储访问会话工厂（打开会话的目录租赁）。</summary>
    IStorageAccessSessionFactory StorageAccess { get; }

    /// <summary>上报显式打开失败（STATE-02），由主屏以 STATE-03 提示条呈现。</summary>
    void ReportOpenFailure(string message);

    /// <summary>请求主图回到适应态（OPEN-05）。</summary>
    void RequestFitToView();

    /// <summary>文件读取完成并拥有身份后补齐只读数据库来源（数据库关闭时立即返回）。</summary>
    Task EnsureDatabaseRatingAsync(ImageFile file, CancellationToken cancellationToken, bool notify);

    /// <summary>按当前筛选条与排序设置投影一组文件（与文件栏同一份实现）。</summary>
    PhotoListProjectionResult ProjectFiles(IReadOnlyList<ImageFile> files);

    /// <summary>列表补全后显式补触发一次当前图邻图预取。</summary>
    void PrefetchAroundCurrent();

    /// <summary>围绕指定照片的可见胶片窗（用于后台元数据优先级）。</summary>
    IReadOnlyList<ImageFile> VisibleWindowAround(ImageFile? file);

    /// <summary>当前照片的 EXIF 摘要与控制栏星级不透明度就地重画。</summary>
    void RefreshCurrentFileMetadata();

    /// <summary>目录判定不可用：收起来源浮窗并让工具页离页（STATE-05）。</summary>
    void OnFolderBecameUnavailable();
}
