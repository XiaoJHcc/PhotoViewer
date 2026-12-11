using ReactiveUI;

namespace PhotoViewer.ViewModels.Main;

/// <summary>
/// 目录加载状态投影：目录名、卡片星级就绪态与目录可用性的唯一状态与通知来源。
/// 文件源只做转发，不另存平行字段；可用性通知在文件源完成收口动作后触发（STATE-05）。
/// </summary>
internal sealed class FolderLoadStateProjection : ReactiveObject
{
    private string _folderName = "";
    private bool _areRatingsLoaded = true;
    private volatile bool _isFolderUnavailable;

    /// <summary>当前文件夹名称；单图模式为文件名。</summary>
    public string FolderName
    {
        get => _folderName;
        set => this.RaiseAndSetIfChanged(ref _folderName, value);
    }

    /// <summary>
    /// 当前快照的卡片评分是否已就绪。阶段 1 的临时单图快照与阶段 3 后台加载期间为 false，
    /// 首屏、空目录、单图模式与后台加载完成后为 true。
    /// </summary>
    public bool AreRatingsLoaded
    {
        get => _areRatingsLoaded;
        private set => this.RaiseAndSetIfChanged(ref _areRatingsLoaded, value);
    }

    /// <summary>当前已提交目录是否不可访问（STATE-05）；写入只在 UI 线程，读取可跨线程。</summary>
    public bool IsFolderUnavailable => _isFolderUnavailable;

    /// <summary>目录可用性变化：状态已落定且依赖面板已收口后触发。</summary>
    public event Action? AvailabilityChanged;

    /// <summary>设置卡片星级就绪态；值未变化时不发通知。</summary>
    public void SetRatingsLoaded(bool loaded) => AreRatingsLoaded = loaded;

    /// <summary>切换目录可用性；返回是否发生状态变化。</summary>
    public bool SetUnavailable(bool unavailable)
    {
        if (_isFolderUnavailable == unavailable) return false;
        _isFolderUnavailable = unavailable;
        return true;
    }

    /// <summary>收口动作完成后通知可用性订阅者。</summary>
    public void NotifyAvailabilityChanged() => AvailabilityChanged?.Invoke();
}
