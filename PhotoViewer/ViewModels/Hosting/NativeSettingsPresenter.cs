using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.ViewModels.Hosting;

/// <summary>
/// 原生设置页展示器接口。
/// 由平台层实现具体的原生弹窗展示逻辑，共享层只负责发起调用。
/// </summary>
public interface INativeSettingsPresenter
{
    /// <summary>
    /// 尝试展示原生设置页。
    /// </summary>
    /// <param name="settings">当前共享设置 ViewModel。</param>
    /// <returns>成功接管展示时返回 true，否则返回 false。</returns>
    bool TryPresent(SettingsViewModel settings);
}
