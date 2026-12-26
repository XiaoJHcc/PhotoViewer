using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System.Globalization;
using System.Xml;
using MetadataExtractor;
using MetadataExtractor.Formats.Xmp;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Storage;
using XmpCore;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.Exif;

public enum XmpRatingState
{
    Missing,
    Rated,
    Rejected,

    /// <summary>包可解析，但 Rating 值本身不可用（非整数、越界）或包内容损坏。</summary>
    Invalid,

    Conflict,

    /// <summary>来源根本无法读取：I/O 失败、权限被拒、容器结构不识别、包超过解析上限。</summary>
    Unreadable,
}

public enum XmpRatingSource
{
    Embedded,
    Sidecar,

    /// <summary>相机 PTP 等协议源在枚举阶段给出的只读星级。</summary>
    Protocol,

    /// <summary>本地永久资产库 <c>library.db</c> 中按确定性拍摄身份关联的星级记录。</summary>
    Database,
}

public readonly record struct XmpRatingSnapshot(
    XmpRatingState State,
    int? Value,
    XmpRatingSource Source,
    string? Error = null)
{
    /// <summary>筛选与显示用的数值：Rated 取原值、Rejected 为 -1、其余（含 Unreadable）为 0。</summary>
    public int NumericValue => State switch
    {
        XmpRatingState.Rated => Value ?? 0,
        XmpRatingState.Rejected => -1,
        _ => 0,
    };

    /// <summary>可写入/可比较的数值；Missing / Invalid / Conflict / Unreadable 为 null（不与 0 混同）。</summary>
    public int? ValueOrNull => State is XmpRatingState.Rated or XmpRatingState.Rejected
        ? State == XmpRatingState.Rejected ? -1 : Value
        : null;

    /// <summary>只要 Rated 才算有星级；Rejected 与缺失/无效/不可读都返回 0，仅用于旧调用方。</summary>
    public int ValueOrZero => State == XmpRatingState.Rated ? Value!.Value : 0;

    public static XmpRatingSnapshot Missing(XmpRatingSource source) =>
        new(XmpRatingState.Missing, null, source);

    public static XmpRatingSnapshot Unreadable(XmpRatingSource source, string error) =>
        new(XmpRatingState.Unreadable, null, source, error);
}

/// <summary>内嵌 XMP 目录写入预检结果：数量/扩展声明/空元数据与合并快照。</summary>
public sealed record EmbeddedRatingProbe(
    int XmpDirectoryCount,
    bool HasExtendedXmp,
    bool HasNullMeta,
    XmpRatingSnapshot Snapshot);

public static class XmpRatingReader
{
    private static readonly ILogger Log = AppLog.For(typeof(XmpRatingReader));

    public const string XmpNamespace = "http://ns.adobe.com/xap/1.0/";
    public const string XmpNoteNamespace = "http://ns.adobe.com/xmp/note/";

    public static XmpRatingSnapshot Read(IXmpMeta? xmp, XmpRatingSource source = XmpRatingSource.Embedded)
    {
        if (xmp == null)
        {
            return new XmpRatingSnapshot(
                XmpRatingState.Invalid, null, source, Strings.Reason.XmpEmpty);
        }

        var property = xmp.GetProperty(XmpNamespace, "Rating");
        if (property?.Value == null) return XmpRatingSnapshot.Missing(source);
        if (!int.TryParse(property.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return new XmpRatingSnapshot(XmpRatingState.Invalid, null, source, Strings.Reason.XmpRatingNotInteger);
        if (value == -1) return new XmpRatingSnapshot(XmpRatingState.Rejected, -1, source);
        if (value is >= 0 and <= 5) return new XmpRatingSnapshot(XmpRatingState.Rated, value, source);
        return new XmpRatingSnapshot(XmpRatingState.Invalid, null, source, Strings.Reason.XmpRatingOutOfRange);
    }

    public static XmpRatingSnapshot ReadPacket(byte[] packet, XmpRatingSource source)
    {
        ArgumentNullException.ThrowIfNull(packet);
        return Read(XmpMetaFactory.ParseFromBuffer(packet), source);
    }

    /// <summary>
    /// 合并同一文件的多份 XMP 目录。每个目录各自独立判定（Missing 也参与比较）：
    /// 任一份不可读/无效先返回该状态；否则全部目录必须状态与取值一致，
    /// 一份 Rated 另一份 Missing（或取值不同）判 <see cref="XmpRatingState.Conflict"/>。
    /// </summary>
    public static XmpRatingSnapshot ReadDirectories(
        IEnumerable<XmpDirectory> directories,
        XmpRatingSource source = XmpRatingSource.Embedded)
    {
        var snapshots = directories
            .Select(directory => ReadSafely(directory.XmpMeta, source))
            .ToArray();
        if (snapshots.Length == 0) return XmpRatingSnapshot.Missing(source);
        var brokenIndex = Array.FindIndex(snapshots, snapshot =>
            snapshot.State is XmpRatingState.Invalid or XmpRatingState.Unreadable);
        if (brokenIndex >= 0) return snapshots[brokenIndex];
        var first = snapshots[0];
        return snapshots.All(snapshot => snapshot.State == first.State && snapshot.Value == first.Value)
            ? first
            : new XmpRatingSnapshot(XmpRatingState.Conflict, null, source, Strings.Reason.XmpConflictInFile);
    }

    /// <summary>单个目录的读取：包内容损坏（XML/XMP 解析失败）判 Invalid，不让一个坏目录吞掉其余信息。</summary>
    private static XmpRatingSnapshot ReadSafely(IXmpMeta? xmp, XmpRatingSource source)
    {
        try
        {
            return Read(xmp, source);
        }
        catch (Exception exception) when (exception is XmpException or XmlException)
        {
            Log.LogError(exception, "XMP 解析失败：");
            return new XmpRatingSnapshot(
                XmpRatingState.Invalid, null, source, Strings.Reason.XmpInvalid);
        }
    }

    public static async Task<XmpRatingSnapshot> ReadEmbeddedAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        var directories = ImageMetadataReader.ReadMetadata(stream);
        return ReadDirectories(directories.OfType<XmpDirectory>());
    }

    /// <summary>
    /// 写入预检用：重新读取文件的内嵌 XMP 目录，返回目录数量、是否含 extended XMP、
    /// 是否有无法解析的目录以及合并后的星级快照。调用方据此拒绝多目标/扩展 XMP。
    /// </summary>
    public static async Task<EmbeddedRatingProbe> ProbeEmbeddedAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        var directories = ImageMetadataReader
            .ReadMetadata(stream)
            .OfType<XmpDirectory>()
            .ToArray();

        var hasNullMeta = directories.Any(directory => directory.XmpMeta == null);
        var hasExtended = directories.Any(directory =>
            directory.XmpMeta?.GetProperty(XmpNoteNamespace, "HasExtendedXMP")?.Value != null);

        XmpRatingSnapshot snapshot;
        if (directories.Length == 0)
        {
            snapshot = XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);
        }
        else if (directories.Length > 1)
        {
            snapshot = new XmpRatingSnapshot(
                XmpRatingState.Conflict,
                null,
                XmpRatingSource.Embedded,
                Strings.Reason.XmpMultiplePackets);
        }
        else if (hasNullMeta)
        {
            snapshot = new XmpRatingSnapshot(
                XmpRatingState.Invalid,
                null,
                XmpRatingSource.Embedded,
                Strings.Reason.XmpEmpty);
        }
        else
        {
            snapshot = Read(directories[0].XmpMeta);
        }

        return new EmbeddedRatingProbe(directories.Length, hasExtended, hasNullMeta, snapshot);
    }

    /// <summary>
    /// 读取文件自身的内嵌星级。内嵌是独立来源：sidecar 存在时也不会遮蔽这里的结果。
    /// </summary>
    public static async Task<XmpRatingSnapshot> ReadAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        return await ReadEmbeddedAsync(file, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 读取已存在的同名 sidecar（扩展名忽略大小写，统一目录发现口径）；不存在返回 null，绝不创建。
    /// 存在多个无法唯一归属的候选时返回带歧义原因的 <see cref="XmpRatingState.Conflict"/>，不猜测挑选；
    /// 目录访问被拒绝或授权被撤销时按存储错误上抛，不伪装成 sidecar 不存在。
    /// </summary>
    public static async Task<XmpRatingSnapshot?> ReadSidecarAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        var sidecars = await RatingSourceReader.FindSidecarsAsync(file, cancellationToken).ConfigureAwait(false);
        if (sidecars.Count == 0) return null;
        if (sidecars.Count > 1)
            return new XmpRatingSnapshot(
                XmpRatingState.Conflict,
                null,
                XmpRatingSource.Sidecar,
                XmpSidecarDiscovery.AmbiguousSidecarReason);
        var sidecar = sidecars[0];
        await using var stream = await sidecar.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        using var packet = new MemoryStream();
        await stream.CopyToAsync(packet, cancellationToken).ConfigureAwait(false);
        return ReadPacket(packet.ToArray(), XmpRatingSource.Sidecar);
    }

    public static string SidecarName(string fileName) =>
        Path.GetFileNameWithoutExtension(fileName) + ".xmp";
}
