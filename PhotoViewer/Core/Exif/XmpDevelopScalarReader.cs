using System.Globalization;
using System.Xml.Linq;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 从完整 XMP 包（含 Rust <c>xmp::write::packet</c> 产物）只读提取 <c>crs</c> 标量与调色基线参数。
/// 只产出可安全交给 <see cref="XmpDevelopSidecarWriter.UpdateAsync"/> 的标量编辑；
/// 不修改输入包，不解析 DTD，不把嵌套结构或曲线转成标量。
/// </summary>
public static class XmpDevelopScalarReader
{
    private static readonly HashSet<string> ExcludedScalarNames = new(StringComparer.Ordinal)
    {
        "Version",
        "HasSettings",
        "AlreadyApplied",
        "CompressedSettings",
    };

    public static IReadOnlyList<XmpDevelopScalarEdit> ReadEdits(byte[] packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (packet.Length == 0)
            throw new InvalidDataException("XMP 包为空");

        var document = XmpDevelopEditor.LoadDocument(packet);
        var target = XmpDevelopEditor.FindSingleTargetDescription(document);
        var crs = XmpDevelopEditor.Crs;

        var edits = new List<XmpDevelopScalarEdit>();
        var seen = new HashSet<XName>();

        foreach (var attribute in target.Attributes())
        {
            if (attribute.IsNamespaceDeclaration || attribute.Name.NamespaceName != crs.NamespaceName)
                continue;
            if (!IsEligibleScalarName(attribute.Name.LocalName))
                continue;

            var slot = XmpDevelopEditor.ResolveScalarSlot(target, attribute.Name);
            string value = XmpDevelopEditor.GetSlotValue(slot)!;
            if (seen.Add(attribute.Name))
                edits.Add(new XmpDevelopScalarEdit(crs.NamespaceName, attribute.Name.LocalName, value));
        }

        foreach (var element in target.Elements())
        {
            if (element.Name.NamespaceName != crs.NamespaceName || !IsSimpleElement(element))
                continue;
            if (!IsEligibleScalarName(element.Name.LocalName))
                continue;

            var slot = XmpDevelopEditor.ResolveScalarSlot(target, element.Name);
            string value = XmpDevelopEditor.GetSlotValue(slot)!;
            if (!seen.Add(element.Name))
                throw new InvalidDataException($"重复标量目标 crs:{element.Name.LocalName}");

            edits.Add(new XmpDevelopScalarEdit(crs.NamespaceName, element.Name.LocalName, value));
        }

        if (edits.Count == 0)
            throw new InvalidDataException("XMP 包中没有可交给调色写器的 crs 标量");

        return edits;
    }

    public static XmpDevelopBaseline ReadBaseline(byte[] packet, string rawFileName)
    {
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(rawFileName);
        if (packet.Length == 0)
            throw new InvalidDataException("XMP 包为空");

        var document = XmpDevelopEditor.LoadDocument(packet);
        var target = XmpDevelopEditor.FindSingleTargetDescription(document);
        return ReadBaselineScalars(target);
    }

    /// <summary>
    /// 只读尝试读取基线：结构可读取但缺 CameraProfile、无 Look（如非增强 profile）、
    /// 只有 IncrementalTemperature/IncrementalTint 而无绝对温度或字段值非法时返回 <c>false</c>；
    /// 包为空、XML 损坏（含 DTD）或 RDF/Description 结构歧义时仍抛 <see cref="InvalidDataException"/>。
    /// </summary>
    public static bool TryReadBaseline(byte[] packet, string rawFileName, out XmpDevelopBaseline? baseline)
    {
        baseline = null;
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(rawFileName);
        if (packet.Length == 0)
            throw new InvalidDataException("XMP 包为空");

        XDocument document;
        try
        {
            document = XmpDevelopEditor.LoadDocument(packet);
        }
        catch (System.Xml.XmlException exception)
        {
            throw new InvalidDataException("XMP 包 XML 损坏或包含禁止的 DTD", exception);
        }

        var target = XmpDevelopEditor.FindSingleTargetDescription(document);
        try
        {
            baseline = ReadBaselineScalars(target);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    public static IReadOnlyDictionary<string, string> ScalarMap(IReadOnlyList<XmpDevelopScalarEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            ArgumentNullException.ThrowIfNull(edit);
            if (!string.Equals(edit.NamespaceUri, XmpDevelopNamespaces.CameraRaw, StringComparison.Ordinal) ||
                edit.Value == null ||
                !map.TryAdd(edit.LocalName, edit.Value))
            {
                throw new ArgumentException("标量编辑列表含非 crs 项、空值或重复本地名", nameof(edits));
            }
        }

        return map;
    }

    /// <summary>
    /// 按打开快照比较当前标量：仅返回本地名新增或原始值字符串发生序数变化的当前编辑项，保留原始字符串与当前顺序。
    /// </summary>
    public static IReadOnlyList<XmpDevelopScalarEdit> DiffScalarEdits(
        IReadOnlyList<XmpDevelopScalarEdit> snapshot,
        IReadOnlyList<XmpDevelopScalarEdit> current)
    {
        var snapshotMap = ScalarMap(snapshot);
        ScalarMap(current);

        var changed = new List<XmpDevelopScalarEdit>();
        foreach (var edit in current)
        {
            if (!snapshotMap.TryGetValue(edit.LocalName, out string? original) ||
                !string.Equals(original, edit.Value, StringComparison.Ordinal))
            {
                changed.Add(edit);
            }
        }

        return changed;
    }

    private static XmpDevelopBaseline ReadBaselineScalars(XElement target)
    {
        var crs = XmpDevelopEditor.Crs;
        string? cameraProfile = ReadScalarValue(target, crs + "CameraProfile");
        if (string.IsNullOrWhiteSpace(cameraProfile))
            throw new InvalidDataException("XMP 缺少有效的 crs:CameraProfile");

        string lookName = ReadLookName(target, crs);
        int temperature = ReadRequiredInt32(target, "Temperature");
        int tint = ReadRequiredInt32(target, "Tint");

        return new XmpDevelopBaseline(cameraProfile, lookName, temperature, tint);
    }

    private static string ReadLookName(XElement target, XNamespace crs)
    {
        var looks = target.Elements(crs + "Look").ToList();
        if (looks.Count != 1)
            throw new InvalidDataException($"crs:Look 必须唯一（实际 {looks.Count}）");

        var look = looks[0];
        var values = new List<string>();
        string? direct = ReadScalarValue(look, crs + "Name");
        if (direct != null) values.Add(direct);

        var lookDescriptions = look.Elements(XmpDevelopEditor.Rdf + "Description").ToList();
        if (lookDescriptions.Count > 1)
            throw new InvalidDataException($"crs:Look 下 rdf:Description 必须唯一（实际 {lookDescriptions.Count}）");
        if (lookDescriptions.Count == 1)
        {
            string? nested = ReadScalarValue(lookDescriptions[0], crs + "Name");
            if (nested != null) values.Add(nested);
        }

        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
            throw new InvalidDataException("crs:Look 缺少唯一的 crs:Name");

        return values[0];
    }

    private static int ReadRequiredInt32(XElement target, string localName)
    {
        string? text = ReadScalarValue(target, XmpDevelopEditor.Crs + localName);
        if (text == null ||
            !int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value))
        {
            throw new InvalidDataException($"crs:{localName} 缺失或不是合法整数：{text}");
        }

        return value;
    }

    private static string? ReadScalarValue(XElement parent, XName name) =>
        XmpDevelopEditor.GetSlotValue(XmpDevelopEditor.ResolveScalarSlot(parent, name));

    private static bool IsEligibleScalarName(string localName) =>
        !ExcludedScalarNames.Contains(localName) &&
        !localName.StartsWith("Table_", StringComparison.Ordinal);

    private static bool IsSimpleElement(XElement element)
    {
        if (element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration))
            return false;
        foreach (var node in element.Nodes())
        {
            if (node.GetType() != typeof(XText))
                return false;
        }

        return true;
    }
}
