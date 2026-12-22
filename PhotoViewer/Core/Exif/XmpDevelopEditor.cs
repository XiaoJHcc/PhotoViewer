using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using XmpCore;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// Camera Raw sidecar 的纯内存 <c>crs</c> 标量编辑器与写前/写后共享硬自检。
/// 只按命名空间 URI 与本地名定位目标 <c>rdf:Description</c> 上的标量，保持原属性/简单元素形态；
/// 不改动其它 XML 结构，不使用 XmpCore 序列化，不扩展评分最小区间写接口。
/// </summary>
public static class XmpDevelopEditor
{
    internal static readonly XNamespace Crs = XmpDevelopNamespaces.CameraRaw;
    internal static readonly XNamespace Rdf = XmpDevelopNamespaces.Rdf;
    internal static readonly XNamespace XmpMeta = XmpDevelopNamespaces.XmpMeta;
    internal static readonly XName HasSettingsName = Crs + "HasSettings";
    internal static readonly XName AlreadyAppliedName = Crs + "AlreadyApplied";

    internal static readonly string[] HslColors =
    [
        "Red", "Orange", "Yellow", "Green", "Aqua", "Blue", "Purple", "Magenta",
    ];

    private static readonly HashSet<string> ReservedEditNames = new(StringComparer.Ordinal)
    {
        "Version",
        "HasSettings",
        "AlreadyApplied",
        "CompressedSettings",
    };

    public static XmpDevelopPackageResult ApplyEdits(
        byte[] originalPacket,
        IReadOnlyList<XmpDevelopScalarEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(originalPacket);
        ArgumentNullException.ThrowIfNull(edits);

        if (originalPacket.Length == 0)
            return XmpDevelopPackageResult.Failure("原始 XMP 包为空");
        if (edits.Count == 0)
            return XmpDevelopPackageResult.Failure("编辑列表为空，不执行调色保存");

        if (!ValidateEdits(edits, out var editError))
            return XmpDevelopPackageResult.Failure(editError!);

        try
        {
            var beforeDoc = LoadDocument(originalPacket);
            var beforeTarget = FindSingleTargetDescription(beforeDoc);
            var beforeRating = ReadSidecarRating(originalPacket);

            if (beforeRating.State is not (XmpRatingState.Missing or XmpRatingState.Rated or XmpRatingState.Rejected))
                return XmpDevelopPackageResult.Failure($"sidecar Rating 状态不支持调色合并：{beforeRating.State}");

            var alreadyApplied = ResolveScalarSlot(beforeTarget, AlreadyAppliedName);
            if (GetSlotValue(alreadyApplied) is { } applied &&
                applied.Trim().Equals("True", StringComparison.OrdinalIgnoreCase))
            {
                return XmpDevelopPackageResult.Failure("输入 AlreadyApplied=True，拒绝重复应用调色设置");
            }

            var hasSettings = ResolveScalarSlot(beforeTarget, HasSettingsName);
            if (GetSlotValue(hasSettings) is { } settings &&
                settings.Trim().Equals("False", StringComparison.OrdinalIgnoreCase))
            {
                return XmpDevelopPackageResult.Failure("输入 HasSettings=False，拒绝重复应用调色设置");
            }

            var editDoc = new XDocument(beforeDoc);
            var target = FindSingleTargetDescription(editDoc);
            foreach (var edit in edits)
            {
                SetScalarPreservingForm(target, XName.Get(edit.LocalName, edit.NamespaceUri), edit.Value);
            }

            SetScalarPreservingForm(target, HasSettingsName, "True");

            var serialized = Serialize(editDoc);
            if (beforeRating.State != XmpRatingState.Missing)
            {
                if (!XmpRatingSpanLocator.TryNormalizeRatingWhitespace(serialized, out var normalized, out var normReason) ||
                    normalized == null)
                {
                    return XmpDevelopPackageResult.Failure($"Rating 邻域空白规范化失败：{normReason}");
                }

                serialized = normalized;
            }

            return VerifyEditedPacket(originalPacket, serialized, edits);
        }
        catch (Exception exception) when (IsDocumentException(exception))
        {
            return XmpDevelopPackageResult.Failure($"调色 XMP 合并失败：{exception.Message}");
        }
    }

    /// <summary>
    /// 写前与写后共用的硬自检：目标标量生效且形态保持、非目标 XML 结构语义全等、
    /// <c>Table_*</c> UTF-8 值 SHA-256 不变、<see cref="XmpRatingReader"/> 状态与值不变，
    /// 以及 Rating 邻域空白余量与 -1 ↔ 5 双向原位写预演。
    /// </summary>
    public static XmpDevelopPackageResult VerifyEditedPacket(
        byte[] originalPacket,
        byte[] candidatePacket,
        IReadOnlyList<XmpDevelopScalarEdit> expectedEdits)
    {
        ArgumentNullException.ThrowIfNull(originalPacket);
        ArgumentNullException.ThrowIfNull(candidatePacket);
        ArgumentNullException.ThrowIfNull(expectedEdits);

        if (!ValidateEdits(expectedEdits, out var editError))
            return XmpDevelopPackageResult.Failure(editError!);

        try
        {
            var beforeDoc = LoadDocument(originalPacket);
            var afterDoc = LoadDocument(candidatePacket);
            var beforeTarget = FindSingleTargetDescription(beforeDoc);
            var afterTarget = FindSingleTargetDescription(afterDoc);

            var allowedNames = new HashSet<XName>();
            foreach (var edit in expectedEdits)
            {
                var name = XName.Get(edit.LocalName, edit.NamespaceUri);
                allowedNames.Add(name);
                var beforeSlot = ResolveScalarSlot(beforeTarget, name);
                var afterSlot = ResolveScalarSlot(afterTarget, name);
                var expectedKind = beforeSlot.Kind == ScalarSlotKind.Missing
                    ? ScalarSlotKind.Attribute
                    : beforeSlot.Kind;
                if (afterSlot.Kind != expectedKind || GetSlotValue(afterSlot) != edit.Value)
                {
                    return XmpDevelopPackageResult.Failure(
                        $"目标 crs:{edit.LocalName} 值或属性/元素形态不符合预期");
                }
            }

            var hasSettingsAfter = ResolveScalarSlot(afterTarget, HasSettingsName);
            if (GetSlotValue(hasSettingsAfter) != "True")
                return XmpDevelopPackageResult.Failure("编辑保存后 HasSettings 必须为 True");

            allowedNames.Add(HasSettingsName);
            if (!AreStructurallyEqualOutsideTargets(
                    beforeDoc, afterDoc, beforeTarget, afterTarget, allowedNames))
            {
                return XmpDevelopPackageResult.Failure("非目标 XML 结构或属性语义发生变化");
            }

            if (!CollectTableDigests(beforeDoc).SequenceEqual(CollectTableDigests(afterDoc)))
                return XmpDevelopPackageResult.Failure("Table_* 负载 SHA-256 发生变化");

            var beforeRating = ReadSidecarRating(originalPacket);
            var afterRating = ReadSidecarRating(candidatePacket);
            if (beforeRating.State != afterRating.State || beforeRating.Value != afterRating.Value)
            {
                return XmpDevelopPackageResult.Failure(
                    $"Rating 语义改变：{beforeRating.State}/{beforeRating.Value} -> {afterRating.State}/{afterRating.Value}");
            }

            return VerifyRatingNeighborhoodAndRehearsal(candidatePacket, beforeRating.State != XmpRatingState.Missing)
                ? XmpDevelopPackageResult.Success(candidatePacket)
                : XmpDevelopPackageResult.Failure("Rating 空白余量不足或 -1 ↔ 5 双向原位写预演失败");
        }
        catch (Exception exception) when (IsDocumentException(exception))
        {
            return XmpDevelopPackageResult.Failure($"调色 XMP 自检失败：{exception.Message}");
        }
    }

    internal static bool VerifyRatingNeighborhoodAndRehearsal(byte[] packet, bool expectRating)
    {
        var snapshot = ReadSidecarRating(packet);
        if (!expectRating)
        {
            if (snapshot.State != XmpRatingState.Missing ||
                XmpRatingSpanLocator.TryLocate(packet, out _, out _))
            {
                return false;
            }

            return true;
        }

        if (snapshot.State is not (XmpRatingState.Rated or XmpRatingState.Rejected) ||
            !XmpRatingSpanLocator.TryLocate(packet, out var span, out _) ||
            CountXmlWhitespace(packet, span.MarkupEnd) < 2)
        {
            return false;
        }

        return XmpRatingSpanLocator.TrySetValue(packet, -1, out var toNegative, out _) &&
            toNegative != null &&
            XmpRatingSpanLocator.TrySetValue(toNegative, 5, out _, out _) &&
            XmpRatingSpanLocator.TrySetValue(packet, 5, out var toFive, out _) &&
            toFive != null &&
            XmpRatingSpanLocator.TrySetValue(toFive, -1, out _, out _);
    }

    internal static XDocument LoadDocument(byte[] packet)
    {
        if (packet.Length == 0) throw new XmlException("空 XML 包");
        if (packet.Length >= 2 &&
            ((packet[0] == 0xFF && packet[1] == 0xFE) || (packet[0] == 0xFE && packet[1] == 0xFF)))
        {
            throw new XmlException("只支持 UTF-8 XMP 包");
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = false,
            IgnoreProcessingInstructions = false,
            IgnoreWhitespace = false,
        };
        using var stream = new MemoryStream(packet, writable: false);
        using var reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
    }

    internal static byte[] Serialize(XDocument document)
    {
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            OmitXmlDeclaration = document.Declaration is null,
            Indent = false,
            NewLineHandling = NewLineHandling.None,
            CloseOutput = false,
        };
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, settings))
        {
            document.Save(writer);
        }

        return stream.ToArray();
    }

    internal static XElement FindSingleTargetDescription(XDocument document)
    {
        var rdfs = document.Descendants(Rdf + "RDF").ToList();
        if (rdfs.Count != 1)
            throw new InvalidDataException($"XMP 必须包含唯一 rdf:RDF（实际 {rdfs.Count}）");

        var descriptions = rdfs[0].Elements(Rdf + "Description").ToList();
        if (descriptions.Count != 1)
            throw new InvalidDataException($"rdf:RDF 必须包含唯一顶层 rdf:Description（实际 {descriptions.Count}）");

        return descriptions[0];
    }

    internal enum ScalarSlotKind
    {
        Missing,
        Attribute,
        SimpleElement,
    }

    internal readonly record struct ScalarSlot(ScalarSlotKind Kind, XAttribute? Attribute, XElement? Element);

    internal static ScalarSlot ResolveScalarSlot(XElement description, XName name)
    {
        var attribute = description.Attribute(name);
        var elements = description.Elements(name).ToList();
        if (attribute != null && elements.Count > 0)
            throw new InvalidDataException($"{name.LocalName} 同时以属性和子元素出现");
        if (elements.Count > 1)
            throw new InvalidDataException($"{name.LocalName} 子元素重复（{elements.Count}）");

        if (attribute != null) return new ScalarSlot(ScalarSlotKind.Attribute, attribute, null);
        if (elements.Count == 1)
        {
            var element = elements[0];
            if (!IsSimpleElement(element))
                throw new InvalidDataException($"{name.LocalName} 不是简单标量元素");
            return new ScalarSlot(ScalarSlotKind.SimpleElement, null, element);
        }

        return new ScalarSlot(ScalarSlotKind.Missing, null, null);
    }

    internal static string? GetSlotValue(ScalarSlot slot) => slot.Kind switch
    {
        ScalarSlotKind.Attribute => slot.Attribute!.Value,
        ScalarSlotKind.SimpleElement => slot.Element!.Value,
        _ => null,
    };

    internal static void SetScalarPreservingForm(XElement description, XName name, string value)
    {
        var slot = ResolveScalarSlot(description, name);
        switch (slot.Kind)
        {
            case ScalarSlotKind.Attribute:
                slot.Attribute!.Value = value;
                break;
            case ScalarSlotKind.SimpleElement:
                slot.Element!.Value = value;
                break;
            default:
                description.SetAttributeValue(name, value);
                break;
        }
    }

    internal static XmpRatingSnapshot ReadSidecarRating(byte[] packet) =>
        XmpRatingReader.ReadPacket(packet, XmpRatingSource.Sidecar);

    private static bool ValidateEdits(IReadOnlyList<XmpDevelopScalarEdit> edits, out string? error)
    {
        var seen = new HashSet<XName>();
        foreach (var edit in edits)
        {
            if (edit == null || edit.Value == null)
            {
                error = "编辑项或编辑值不能为 null";
                return false;
            }

            if (!string.Equals(edit.NamespaceUri, XmpDevelopNamespaces.CameraRaw, StringComparison.Ordinal))
            {
                error = $"产品调色写器只接受 crs 命名空间（拒绝 {edit.NamespaceUri}）";
                return false;
            }

            if (string.IsNullOrEmpty(edit.LocalName) || !IsValidNcName(edit.LocalName))
            {
                error = "编辑项 localName 不是合法 XML 本地名";
                return false;
            }

            if (edit.LocalName.StartsWith("Table_", StringComparison.Ordinal) ||
                ReservedEditNames.Contains(edit.LocalName))
            {
                error = $"crs:{edit.LocalName} 属受保护结构/记账字段，不允许作为显式标量编辑目标";
                return false;
            }

            var name = XName.Get(edit.LocalName, edit.NamespaceUri);
            if (!seen.Add(name))
            {
                error = $"重复声明编辑目标 crs:{edit.LocalName}";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static bool IsSimpleElement(XElement element)
    {
        if (element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration)) return false;
        foreach (var node in element.Nodes())
        {
            if (node.GetType() != typeof(XText)) return false;
        }

        return true;
    }

    private static bool AreStructurallyEqualOutsideTargets(
        XNode before,
        XNode after,
        XElement beforeTarget,
        XElement afterTarget,
        HashSet<XName> allowedNames)
    {
        if (before.GetType() != after.GetType()) return false;

        switch (before)
        {
            case XDocument beforeDocument:
            {
                var beforeChildren = SignificantChildren(beforeDocument.Nodes());
                var afterChildren = SignificantChildren(((XDocument)after).Nodes());
                return CompareChildList(beforeChildren, afterChildren);
            }
            case XElement beforeElement:
            {
                var afterElement = (XElement)after;
                if (beforeElement.Name != afterElement.Name) return false;

                bool isTarget = ReferenceEquals(beforeElement, beforeTarget) &&
                    ReferenceEquals(afterElement, afterTarget);
                var beforeAttributes = NonNamespaceAttributes(beforeElement, isTarget ? allowedNames : null);
                var afterAttributes = NonNamespaceAttributes(afterElement, isTarget ? allowedNames : null);
                if (beforeAttributes.Count != afterAttributes.Count ||
                    beforeAttributes.Any(pair =>
                        !afterAttributes.TryGetValue(pair.Key, out var value) ||
                        !string.Equals(pair.Value, value, StringComparison.Ordinal)))
                {
                    return false;
                }

                var beforeChildren = SignificantChildren(beforeElement.Nodes());
                var afterChildren = SignificantChildren(afterElement.Nodes());
                if (beforeChildren.Count != afterChildren.Count) return false;

                for (int index = 0; index < beforeChildren.Count; index++)
                {
                    if (isTarget &&
                        beforeChildren[index] is XElement beforeChild &&
                        afterChildren[index] is XElement afterChild &&
                        allowedNames.Contains(beforeChild.Name) &&
                        beforeChild.Name == afterChild.Name)
                    {
                        if (IsSimpleElement(beforeChild) != IsSimpleElement(afterChild)) return false;
                        continue;
                    }

                    if (!AreStructurallyEqualOutsideTargets(
                            beforeChildren[index], afterChildren[index], beforeTarget, afterTarget, allowedNames))
                    {
                        return false;
                    }
                }

                return true;
            }
            case XProcessingInstruction beforePi:
                var afterPi = (XProcessingInstruction)after;
                return string.Equals(beforePi.Target, afterPi.Target, StringComparison.Ordinal) &&
                    string.Equals(beforePi.Data, afterPi.Data, StringComparison.Ordinal);
            case XComment beforeComment:
                return string.Equals(beforeComment.Value, ((XComment)after).Value, StringComparison.Ordinal);
            case XText beforeText:
                return string.Equals(beforeText.Value, ((XText)after).Value, StringComparison.Ordinal);
            default:
                return false;
        }

        bool CompareChildList(List<XNode> left, List<XNode> right)
        {
            if (left.Count != right.Count) return false;
            for (int index = 0; index < left.Count; index++)
            {
                if (!AreStructurallyEqualOutsideTargets(
                        left[index], right[index], beforeTarget, afterTarget, allowedNames))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static Dictionary<XName, string> NonNamespaceAttributes(XElement element, HashSet<XName>? excluded)
    {
        var result = new Dictionary<XName, string>();
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration) continue;
            if (excluded != null && excluded.Contains(attribute.Name)) continue;
            result[attribute.Name] = attribute.Value;
        }

        return result;
    }

    private static List<XNode> SignificantChildren(IEnumerable<XNode> nodes) =>
        nodes.Where(node => node.GetType() != typeof(XText) || !string.IsNullOrWhiteSpace(((XText)node).Value))
            .ToList();

    private static List<string> CollectTableDigests(XDocument document)
    {
        var items = new List<string>();
        foreach (var element in document.Descendants())
        {
            foreach (var attribute in element.Attributes())
            {
                if (!attribute.IsNamespaceDeclaration &&
                    attribute.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal))
                {
                    items.Add($"A|{attribute.Name.NamespaceName}|{attribute.Name.LocalName}|{Sha256Hex(attribute.Value)}");
                }
            }

            if (element.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal) && !element.HasElements)
            {
                items.Add($"E|{element.Name.NamespaceName}|{element.Name.LocalName}|{Sha256Hex(element.Value)}");
            }
        }

        items.Sort(StringComparer.Ordinal);
        return items;
    }

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static int CountXmlWhitespace(byte[] packet, int start)
    {
        var count = 0;
        for (int index = start; index < packet.Length; index++)
        {
            byte value = packet[index];
            if (value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') count++;
            else break;
        }

        return count;
    }

    private static bool IsValidNcName(string localName)
    {
        try
        {
            XmlConvert.VerifyNCName(localName);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static bool IsDocumentException(Exception exception) =>
        exception is XmlException or InvalidDataException or XmpException or ArgumentException or InvalidOperationException;

    internal static string FormatInvariant(int value) => value.ToString(CultureInfo.InvariantCulture);
}
