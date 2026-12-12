using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Decoding;

/// <summary>单次 HEIF 解码的不可变结果：图像与本次请求的失败原因，绝不跨请求共享。</summary>
public readonly record struct HeifDecodeResult(DecodedImage? Image, string? FailureReason)
{
    /// <summary>本次解码是否产出图像。</summary>
    public bool Success => Image != null;
}

public interface IHeifDecoder
{
    bool IsSupported { get; }

    /// <summary>解码产物是否已是显示朝向(解码器内部应用了方向)。true 时 <see cref="BitmapLoader"/> 不再二次旋转。</summary>
    bool OutputPreRotated { get; }

    /// <summary>
    /// 解码 HEIF 图像;<paramref name="maxSize"/> 非空时代理缩解码(长边上限像素,质量不低于 Mitchell 级重采样),
    /// null 时全分辨率。失败返回 null。
    /// </summary>
    Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize);

    /// <summary>
    /// 带诊断结果的解码。默认实现包装 <see cref="DecodeAsync"/>，无法细分原因时返回通用原因；
    /// 有具体失败信息的平台解码器应覆盖本方法。
    /// </summary>
    async Task<HeifDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
    {
        var image = await DecodeAsync(file, maxSize).ConfigureAwait(false);
        return new HeifDecodeResult(image, image == null ? "HEIF 解码器返回空（未提供细分原因）" : null);
    }
}

public static class HeifLoader
{
    private static IHeifDecoder? _decoder;
    private static SemaphoreSlim _cpuDecodeSemaphore = new(8, 8);
    private static volatile int _cpuDecodeParallelism = 8;

    /// <summary>当前注入的 HEIF 解码器；未注入为 null（装配快照与自检查询口径）。</summary>
    internal static IHeifDecoder? CurrentOrNull => _decoder;

    // 由各平台启动时注入具体实现；未注入即视为当前平台不支持 HEIF，不回退到空实现实例。
    public static void Initialize(IHeifDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        // 先过冻结闸再赋值：被拒绝时解码后端保持旧实现。
        if (!PlatformFreezeGate.GuardReplace("HeifDecoder", _decoder, decoder)) return;
        _decoder = decoder;
    }

    /// <summary>当前平台是否有可用的 HEIF 解码器。</summary>
    public static bool IsSupported => _decoder?.IsSupported == true;

    /// <summary>当前解码器产物是否已是显示朝向。</summary>
    public static bool OutputPreRotated => _decoder?.IsSupported == true && _decoder.OutputPreRotated;

    public static bool IsHeifFile(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return false;
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension is ".heif" or ".heic" or ".avif" or ".hif";
    }

    public static bool IsHeifFile(IFileRef file)
    {
        if (file is null) return false;
        // 先用显示名识别（SAF document id 可能没有扩展名），再看本地路径。
        try
        {
            if (IsHeifFile(file.Name)) return true;
        }
        catch
        {
            // Name 不可用时继续尝试本地路径。
        }

        var localPath = file.TryGetLocalPath();
        return !string.IsNullOrEmpty(localPath) && IsHeifFile(localPath);
    }

    /// <summary>
    /// 解码 HEIF;<paramref name="maxSize"/> 为代理长边上限(null = 全分辨率)。
    /// 只需图像时使用此便捷包装；需要本次失败原因时用 <see cref="DecodeWithDiagnosticsAsync"/>。
    /// </summary>
    public static async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize = null)
        => (await DecodeWithDiagnosticsAsync(file, maxSize).ConfigureAwait(false)).Image;

    /// <summary>带本次请求独立诊断结果的 HEIF 解码。</summary>
    public static Task<HeifDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize = null)
    {
        var decoder = _decoder;
        if (decoder?.IsSupported != true)
        {
            return Task.FromResult(new HeifDecodeResult(
                null, "HEIF 解码器不可用（未初始化或当前平台不支持）"));
        }

        return decoder.DecodeWithDiagnosticsAsync(file, maxSize);
    }

    /// <summary>
    /// 设置 CPU 软件解码路径的最大并发数。
    /// </summary>
    public static void SetCpuDecodeParallelism(int parallelism)
    {
        var clamped = Math.Max(1, parallelism);
        if (clamped == _cpuDecodeParallelism)
        {
            return;
        }

        Interlocked.Exchange(ref _cpuDecodeSemaphore, new SemaphoreSlim(clamped, clamped));
        _cpuDecodeParallelism = clamped;
    }

    /// <summary>
    /// 在 CPU 软件解码预算下执行任务。
    /// </summary>
    public static async Task<T> RunCpuDecodeAsync<T>(Func<Task<T>> action)
    {
        var semaphore = _cpuDecodeSemaphore;
        await semaphore.WaitAsync();
        try
        {
            return await action();
        }
        finally
        {
            semaphore.Release();
        }
    }

}
