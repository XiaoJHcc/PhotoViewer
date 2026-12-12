using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Storage.IO;

/// <summary>
/// 本地路径的介质画像入口：平台在启动期注入卷探测，本地引用构造时只探测一次并缓存结果。
/// <para>探测按打开目录的路径调用；枚举子项直接继承父目录画像，不对每个文件重复探测。
/// 未注入探测或探测失败时按 <see cref="StorageProfile.LocalFast"/> 处理。</para>
/// </summary>
public static class LocalStorageProfile
{
    private static Func<string, StorageProfile>? s_detector;

    /// <summary>注入卷探测；传 null 恢复默认。平台探测器必须同步、幂等且不抛异常。</summary>
    public static void Configure(Func<string, StorageProfile>? detector)
        => Volatile.Write(ref s_detector, detector);

    /// <summary>探测单个本地路径的画像；探测不可用时退回本机高速卷。</summary>
    public static StorageProfile Detect(string localPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        var detector = Volatile.Read(ref s_detector);
        if (detector is null) return StorageProfile.LocalFast;

        try
        {
            return detector(localPath);
        }
        catch (Exception)
        {
            // 画像只影响调度与读取策略：任何探测异常都不该让引用构造失败。
            return StorageProfile.LocalFast;
        }
    }
}
