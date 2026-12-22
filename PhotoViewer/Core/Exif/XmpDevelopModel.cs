namespace PhotoViewer.Core.Exif;

public static class XmpDevelopNamespaces
{
    public const string CameraRaw = "http://ns.adobe.com/camera-raw-settings/1.0/";
    public const string Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    public const string XmpMeta = "adobe:ns:meta/";
}

/// <summary>
/// 一个显式声明的 XMP 标量编辑。产品路径只接受 Camera Raw（<c>crs</c>）命名空间；
/// 写器按命名空间 URI 与本地名识别目标并保持原有属性或简单元素形态。
/// </summary>
public sealed record XmpDevelopScalarEdit(string NamespaceUri, string LocalName, string Value)
{
    public static XmpDevelopScalarEdit Crs(string localName, string value) =>
        new(XmpDevelopNamespaces.CameraRaw, localName, value);
}

/// <summary>
/// 新建 RAW 调色 sidecar 的确定性 Camera Raw 调色参数基线。
/// 原始文件名与当前内嵌 Rating 属文件事实，由写器在物理锁内读取后作为参数传入，不由调用方在本模型伪造。
/// </summary>
public sealed record XmpDevelopBaseline(
    string CameraProfile,
    string LookName,
    int AsShotTemperature,
    int AsShotTint);

public sealed record XmpDevelopPackageResult(bool Succeeded, byte[]? Packet, string? Error)
{
    public static XmpDevelopPackageResult Success(byte[] packet) => new(true, packet, null);

    public static XmpDevelopPackageResult Failure(string error) => new(false, null, error);
}
