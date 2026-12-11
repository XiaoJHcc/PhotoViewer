using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Settings;

/// <summary>
/// 平台布局能力开关：启动期由平台壳注入，默认按未实现处理。
/// 与 <c>BitmapLoader.AutomaticCacheLimit</c> 同属 <see cref="AppPlatformSlot.LayoutCapabilities"/> 口径，
/// 写入前先过装配注册表的冻结判定，被拒绝时本地值保持不变。
/// </summary>
public static class LayoutCapabilities
{
    private static bool _phoneLayoutSupported;

    /// <summary>平台是否实现了手机形态的主屏排布；为 true 时布局模式才提供「手机」选项。</summary>
    public static bool PhoneLayoutSupported
    {
        get => _phoneLayoutSupported;
        set
        {
            AppPlatformRegistry.UpdateLayoutCapabilities(current => current with { PhoneLayout = value });
            _phoneLayoutSupported = value;
        }
    }
}
