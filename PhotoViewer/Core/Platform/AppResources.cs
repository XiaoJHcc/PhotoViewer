using System;
using System.IO;

namespace PhotoViewer.Core.Platform;

/// <summary>
/// 应用打包资源访问接口(如内嵌 ONNX 模型)。由各平台头工程实现,Core 经 <see cref="AppResources"/> 门面调用。
/// </summary>
public interface IAppResourceProvider
{
    /// <summary>
    /// 按平台中立逻辑标识打开资源流。调用方负责释放。
    /// </summary>
    /// <param name="logicalPath">包内相对路径,例如 <c>models/dinov3_vits16.onnx</c>。</param>
    /// <returns>资源流;不存在返回 null。</returns>
    Stream? OpenAsset(string logicalPath);
}

/// <summary>
/// 应用资源访问门面。启动期由 UI 层经 <see cref="Initialize"/> 注入实现。
/// </summary>
public static class AppResources
{
    private static IAppResourceProvider? _impl;

    /// <summary>
    /// 注入 UI 层的资源访问实现。
    /// </summary>
    /// <param name="impl">资源访问实现。</param>
    public static void Initialize(IAppResourceProvider impl)
    {
        ArgumentNullException.ThrowIfNull(impl);
        // 先登记后赋值：冻结拒绝时不得留下半替换状态。
        AppPlatformRegistry.Register(AppPlatformSlot.AppResourceProvider, impl);
        _impl = impl;
    }

    /// <summary>
    /// 按逻辑标识打开资源流;资源不存在时返回 null。未注入实现属于装配缺项,直接抛错。
    /// </summary>
    /// <param name="logicalPath">包内相对路径,例如 <c>models/dinov3_vits16.onnx</c>。</param>
    /// <returns>资源流;不存在返回 null。</returns>
    public static Stream? OpenAsset(string logicalPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(logicalPath);
        var impl = _impl ?? throw new InvalidOperationException(
            "AppResources 未初始化:请在应用启动装配阶段调用 AppResources.Initialize。");
        return impl.OpenAsset(logicalPath);
    }
}
