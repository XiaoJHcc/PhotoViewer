namespace PhotoViewer.Core.Storage;

public enum StorageCapability
{
    Unknown,
    Supported,
    Unsupported,
}

public readonly record struct StorageCapabilities
{
    public StorageCapability RandomAccessWrite { get; init; }
    public StorageCapability AtomicReplace { get; init; }
    public StorageCapability CreateChild { get; init; }

    /// <summary>
    /// 显式独立能力：声明目录实现了真实原子新建（同目录临时文件落盘后原子改名落位）。
    /// 不得由 <see cref="CreateChild"/> 与 <see cref="AtomicReplace"/> 自动推导，未实证时保持 <see cref="StorageCapability.Unknown"/>。
    /// </summary>
    public StorageCapability AtomicCreate { get; init; }

    public StorageCapability Delete { get; init; }
    public StorageCapability PersistAccess { get; init; }

    public static StorageCapabilities Local { get; } = new()
    {
        RandomAccessWrite = StorageCapability.Supported,
        AtomicReplace = StorageCapability.Supported,
        CreateChild = StorageCapability.Supported,
        AtomicCreate = StorageCapability.Supported,
        Delete = StorageCapability.Supported,
        PersistAccess = StorageCapability.Unsupported,
    };
}

public readonly record struct StorageRevision(long? Size, DateTimeOffset? LastModified, string? Version = null)
{
    /// <summary>
    /// 复核修订是否仍是同一份内容：大小精确比对，版本串按序数比对，
    /// 修改时间按 <paramref name="lastModifiedTolerance"/> 容差比对（兼容 FAT32/exFAT 与 SMB 的 2 秒粒度）。
    /// 期望值没有任何可比字段时视为无需复核。
    /// </summary>
    public bool Matches(StorageRevision current, TimeSpan lastModifiedTolerance)
    {
        if (lastModifiedTolerance < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lastModifiedTolerance));

        if (Size is null && LastModified is null && Version is null) return true;

        if (Size is { } size && current.Size != size) return false;

        if (LastModified is { } modified)
        {
            if (current.LastModified is not { } currentModified) return false;
            if ((modified - currentModified).Duration() > lastModifiedTolerance) return false;
        }

        return Version is not { } version
            || string.Equals(current.Version, version, StringComparison.Ordinal);
    }

    /// <summary>严格复核（修改时间不容差）。</summary>
    public bool Matches(StorageRevision current) => Matches(current, TimeSpan.Zero);
}
