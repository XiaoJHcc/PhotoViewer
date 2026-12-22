using PhotoViewer.Core.Storage;

namespace PhotoViewer.ViewModels.Hosting;

/// <summary>
/// 独立 RAW 调色窗口展示端口，由原生壳实现。
/// 只接收目标照片文件引用，不引用调色窗口 ViewModel，避免 B3 同层反向依赖与成环。
/// </summary>
public interface IRawDevelopWindowPresenter
{
    /// <summary>为指定照片展示独立调色窗口；窗口已打开时激活既有窗口并切换/确认目标照片。</summary>
    void ShowOrActivateWindow(IFileRef file);
}
