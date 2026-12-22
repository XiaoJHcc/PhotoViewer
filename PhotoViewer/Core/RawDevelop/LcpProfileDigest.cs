using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>LCP 全文件 MD5 大写 hex 摘要：经元数据读取入口流式计算，支持取消与非 Seek 流。</summary>
public static class LcpProfileDigest
{
    private const int BufferSize = 65536;

    public static async Task<string> ComputeAsync(IFileRef file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        return await ComputeStreamAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> ComputeStreamAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = new byte[BufferSize];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            hash.AppendData(buffer.AsSpan(0, read));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string ComputeBytes(ReadOnlySpan<byte> content)
        => Convert.ToHexString(MD5.HashData(content));

    internal static bool IsValidDigest([NotNullWhen(true)] string? digest)
    {
        if (digest is null || digest.Length != 32) return false;
        foreach (char c in digest)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }

        return true;
    }

    internal static bool TryCanonicalizeMd5(string? hex, out string canonical)
    {
        canonical = string.Empty;
        if (hex is null || hex.Length != 32) return false;
        foreach (char c in hex)
        {
            bool hexChar = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hexChar) return false;
        }

        canonical = hex.ToUpperInvariant();
        return true;
    }

    internal static async Task<string> CopyAndComputeAsync(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = new byte[BufferSize];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            hash.AppendData(buffer.AsSpan(0, read));
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static async Task<byte[]> ReadAllBytesAsync(
        Stream stream,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        byte[] buffer = new byte[BufferSize];
        long total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"流内容超过允许读取上限 {maxBytes} 字节");
            memory.Write(buffer.AsSpan(0, read));
        }

        return memory.ToArray();
    }
}
