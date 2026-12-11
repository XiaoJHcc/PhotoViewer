using ReactiveUI;
using System;

namespace PhotoViewer.ViewModels.Main.File;

/// <summary>
/// 文件栏（File）容器视图模型，组合筛选条 + 主缩略图列表 + 相似聚类面板三块。
/// 自身不持有业务状态，仅协调三个子 VM 的生命周期；对组合根的依赖只经窄端口（APP-03）。
/// </summary>
public class FileViewModel : ReactiveObject
{
    public FilterBarViewModel FilterBar { get; }
    public ThumbnailListViewModel ThumbnailList { get; }
#if PHOTOVIEWER_DINO
    public SimilarityPanelViewModel SimilarityPanel { get; }
#endif

    private bool _isRowLayout;
    /// <summary>当前布局是否为行布局（分栏位于上下，内部横向排列）</summary>
    public bool IsRowLayout
    {
        get => _isRowLayout;
        private set => this.RaiseAndSetIfChanged(ref _isRowLayout, value);
    }

    /// <summary>相似聚类面板是否展开（标准版恒为 false）。</summary>
    public bool IsSimilarityPanelOpen => FilterBar.IsSimilarityPanelOpen;

    /// <summary>
    /// 构造文件栏容器视图模型，创建并连接三个子 VM。
    /// </summary>
    /// <param name="host">组合根端口，用于布局、设置与当前照片</param>
    /// <param name="folder">文件源端口，提供已提交快照与目录事件</param>
    public FileViewModel(IFilePaneHost host, IFolderSource folder)
    {
        _isRowLayout = host.IsRowLayout;

        FilterBar = new FilterBarViewModel(host, folder);
        ThumbnailList = new ThumbnailListViewModel(host, folder, FilterBar);
#if PHOTOVIEWER_DINO
        SimilarityPanel = new SimilarityPanelViewModel(host, ThumbnailList, folder);
#endif

        host.IsRowLayoutChanged
            .Subscribe(value => IsRowLayout = value);

#if PHOTOVIEWER_DINO
        // 面板展开/收起由 SimilarityPanelViewModel 按"展开且文件栏可见"自行驱动,
        // 这里只负责把布局可见性变化转告绑定。
        FilterBar.SimilarityPanelToggled += _ =>
        {
            this.RaisePropertyChanged(nameof(IsSimilarityPanelOpen));
        };
#endif
    }
}
