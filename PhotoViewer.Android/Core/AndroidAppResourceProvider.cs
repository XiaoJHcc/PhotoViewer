using System;
using System.IO;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Android.Core;

/// <summary>
/// 从 APK 的 <c>assets/</c> 读取共享打包资源（DINO 模型等）。
/// csproj 用 <c>AndroidAsset</c> 把 <c>PhotoViewer/Assets/Models/*.onnx</c> 链到 <c>Assets/Models/</c>（APK 内为 <c>assets/Models/</c>）。
/// </summary>
public sealed class AndroidAppResourceProvider : IAppResourceProvider
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidAppResourceProvider));

    /// <summary>模型资产在共享工程中的逻辑目录。</summary>
    private const string ModelLogicalDirectory = "models/";

    /// <summary>模型资产在 APK 内的相对路径：AndroidAsset 的 Link 去掉开头的 <c>Assets/</c>。</summary>
    private const string ModelAssetDirectory = "Models/";

    /// <summary>
    /// 按平台中立逻辑资源标识打开 Asset 流。
    /// </summary>
    /// <param name="logicalPath">共享资源标识（如 <c>models/dinov3_vits16.onnx</c>）。</param>
    /// <returns>资源流；不存在返回 null。</returns>
    public Stream? OpenAsset(string logicalPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(logicalPath);
        string relative = logicalPath.Replace('\\', '/').TrimStart('/');
        // csproj 以 Link="Assets\Models\..." 打包，APK 内实际落在 assets/Models/，保留原目录大小写。
        if (!relative.StartsWith(ModelLogicalDirectory, StringComparison.Ordinal))
        {
            Logger.LogWarning("[Native] AndroidAppResourceProvider.OpenAsset 不支持的资源标识 (logicalPath={LogicalPath})", logicalPath);
            return null;
        }

        relative = ModelAssetDirectory + relative[ModelLogicalDirectory.Length..];
        try
        {
            return global::Android.App.Application.Context.Assets?.Open(relative);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] AndroidAppResourceProvider.OpenAsset failed (path={Relative}, hr={HResult})",
                relative, exception.HResult);
            return null;
        }
    }
}
