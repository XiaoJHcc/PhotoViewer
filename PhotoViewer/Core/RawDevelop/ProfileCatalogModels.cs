namespace PhotoViewer.Core.RawDevelop;

/// <summary>用户导入的相机/镜头配置文件类型。</summary>
public enum RawProfileKind
{
    Dcp = 0,
    Lcp = 1,
}

/// <summary>本地 Profile 目录中的内容寻址条目；所有文件引用均为纯文件名。</summary>
public sealed record ProfileCatalogEntry(
    RawProfileKind Kind,
    string Name,
    string Digest,
    string FileName,
    string Alias,
    string? UniqueCameraModel,
    string? CameraProfileDigest,
    string? RenderDataFingerprint);

/// <summary>单次导入结果；<paramref name="Added"/> 为 false 表示同内容条目已存在并去重。</summary>
public sealed record ProfileCatalogImportResult(ProfileCatalogEntry Entry, bool Added);

/// <summary>DCP 语义摘要结果：展示名、全量指纹、渲染相关指纹与机身型号。</summary>
public sealed record DcpProfileFingerprint(
    string? Name,
    string Full,
    string? Render,
    string? UniqueCameraModel);

/// <summary>DCP 摘要注入端口；LCP 不经此端口，直接计算全文件 MD5。</summary>
public interface IDcpProfileFingerprint
{
    DcpProfileFingerprint Compute(ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);
}

/// <summary>备份包导入合并计数。</summary>
public sealed record ProfilePackageImportResult(int AddedCount, int ExistingCount);

public class ProfileCatalogException : Exception
{
    public ProfileCatalogException(string message) : base(message) { }

    public ProfileCatalogException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>目录索引损坏、schema 不受支持或原子写后回读校验失败。</summary>
public sealed class ProfileCatalogIndexException : ProfileCatalogException
{
    public ProfileCatalogIndexException(string message) : base(message) { }

    public ProfileCatalogIndexException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>备份包结构非法、路径越界、内容缺失或摘要复核失败。</summary>
public sealed class ProfilePackageException : ProfileCatalogException
{
    public ProfilePackageException(string message) : base(message) { }

    public ProfilePackageException(string message, Exception innerException) : base(message, innerException) { }
}
