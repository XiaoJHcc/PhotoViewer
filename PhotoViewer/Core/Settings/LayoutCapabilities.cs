using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Settings;

/// <summary>
/// 平台布局能力开关：启动期由平台壳注入，默认按未实现处理。
/// 与 <c>BitmapLoader.AutomaticCacheLimit</c> 同属布局装配口径，写入前先过
/// <see cref="PlatformFreezeGate"/> 的冻结判定，被拒绝时本地值保持不变。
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
            // 先过冻结闸再写入：被拒绝时本地值保持不变。
            if (!PlatformFreezeGate.GuardReplace(
                    "LayoutCapabilities.PhoneLayoutSupported", _phoneLayoutSupported, value))
            {
                return;
            }

            _phoneLayoutSupported = value;
        }
    }

    /// <summary>启动装配一次写入布局口径；冻结判定已由 <c>AppBootstrap</c> 对两项统一完成。</summary>
    internal static void SetFromBootstrap(bool supported) => _phoneLayoutSupported = supported;
}
