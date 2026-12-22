using System.Xml.Linq;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 新建 RAW sidecar 的确定性 Camera Raw 基线生成器。
/// 原始文件名与 Rating 作为显式参数传入（写器在物理锁内播种真实内嵌 Rating）；
/// 输出 xpacket + xmpmeta/RDF/Description，ProcessVersion=15.4、HasSettings=True、AlreadyApplied=False，
/// 显式 CameraProfile / Look / As Shot 白平衡与全部支持标量的默认值；不写虚假 <c>crs:Version</c> 或 Adobe UUID/Copyright。
/// </summary>
public static class XmpDevelopBaselineBuilder
{
    private const string XpacketBeginData = "begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"";
    private const string XpacketEndData = "end=\"w\"";

    private static readonly string[] CurveNames =
    [
        "ToneCurvePV2012",
        "ToneCurvePV2012Red",
        "ToneCurvePV2012Green",
        "ToneCurvePV2012Blue",
    ];

    public static byte[] BuildPacket(string rawFileName, int? rating, XmpDevelopBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ValidateBaselineArguments(rawFileName, rating, baseline);

        XNamespace xmp = XmpRatingReader.XmpNamespace;
        XNamespace crs = XmpDevelopEditor.Crs;
        XNamespace rdf = XmpDevelopEditor.Rdf;
        XNamespace x = XmpDevelopEditor.XmpMeta;

        var description = new XElement(
            rdf + "Description",
            new XAttribute(XNamespace.Xmlns + "crs", crs.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "xmp", xmp.NamespaceName),
            new XAttribute(rdf + "about", string.Empty));

        if (rating is { } seedRating)
        {
            description.Add(new XAttribute(xmp + "Rating", XmpDevelopEditor.FormatInvariant(seedRating)));
        }

        foreach (var (name, value) in BuildExpectedScalars(rawFileName, baseline))
        {
            description.Add(new XAttribute(crs + name, value));
        }

        description.Add(BuildLook(baseline.LookName));
        foreach (var curveName in CurveNames) description.Add(BuildLinearCurve(curveName));
        description.Add(BuildSingleItemSeq("PointColors", EmptyPointColorText()));
        description.Add(BuildSingleItemSeq("ColorVariance", "-50.000000"));

        var root = new XElement(
            x + "xmpmeta",
            new XAttribute(XNamespace.Xmlns + "x", x.NamespaceName),
            new XElement(
                rdf + "RDF",
                new XAttribute(XNamespace.Xmlns + "rdf", rdf.NamespaceName),
                description));

        var document = new XDocument(
            new XProcessingInstruction("xpacket", XpacketBeginData),
            root,
            new XText("\n"),
            new XProcessingInstruction("xpacket", XpacketEndData));

        var bytes = XmpDevelopEditor.Serialize(document);
        if (rating.HasValue)
        {
            if (!XmpRatingSpanLocator.TryNormalizeRatingWhitespace(bytes, out var normalized, out var normReason) ||
                normalized == null)
            {
                throw new InvalidOperationException($"基线 Rating 空白规范化失败：{normReason}");
            }

            bytes = normalized;
        }
        var verify = VerifyPacket(bytes, rawFileName, rating, baseline);
        if (!verify.Succeeded)
            throw new InvalidOperationException($"新建调色基线自检失败：{verify.Error}");
        return bytes;
    }

    public static XmpDevelopPackageResult VerifyPacket(
        byte[] packet,
        string rawFileName,
        int? ratingSeed,
        XmpDevelopBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(baseline);
        try
        {
            ValidateBaselineArguments(rawFileName, ratingSeed, baseline);
        }
        catch (ArgumentException exception)
        {
            return XmpDevelopPackageResult.Failure(exception.Message);
        }

        try
        {
            if (packet.Length >= 3 && packet[0] == 0xEF && packet[1] == 0xBB && packet[2] == 0xBF)
                return XmpDevelopPackageResult.Failure("基线包不得包含 UTF-8 BOM");

            var document = XmpDevelopEditor.LoadDocument(packet);
            var description = XmpDevelopEditor.FindSingleTargetDescription(document);
            var expectedScalars = BuildExpectedScalars(rawFileName, baseline);

            foreach (var (name, value) in expectedScalars)
            {
                var slot = XmpDevelopEditor.ResolveScalarSlot(description, XmpDevelopEditor.Crs + name);
                if (slot.Kind != XmpDevelopEditor.ScalarSlotKind.Attribute ||
                    slot.Attribute!.Value != value)
                {
                    return XmpDevelopPackageResult.Failure($"基线标量 crs:{name} 缺失或值不符");
                }
            }

            if (XmpDevelopEditor.ResolveScalarSlot(description, XmpDevelopEditor.Crs + "Version").Kind !=
                XmpDevelopEditor.ScalarSlotKind.Missing)
            {
                return XmpDevelopPackageResult.Failure("新建基线不得写入 crs:Version");
            }

            int expectedAttributeCount = expectedScalars.Count + (ratingSeed.HasValue ? 1 : 0);
            var actualNonNamespaceAttributes = description.Attributes()
                .Where(a => !a.IsNamespaceDeclaration && a.Name.NamespaceName != XmpDevelopEditor.Rdf.NamespaceName)
                .ToList();
            if (actualNonNamespaceAttributes.Count != expectedAttributeCount)
                return XmpDevelopPackageResult.Failure("新建基线包含未声明的属性");
            foreach (var attribute in actualNonNamespaceAttributes)
            {
                if (attribute.Name.NamespaceName == XmpRatingReader.XmpNamespace &&
                    attribute.Name.LocalName == "Rating") continue;
                if (attribute.Name.NamespaceName != XmpDevelopNamespaces.CameraRaw ||
                    !expectedScalars.Any(pair => pair.Key == attribute.Name.LocalName))
                {
                    return XmpDevelopPackageResult.Failure($"基线含未知属性 {attribute.Name}");
                }
            }

            var look = description.Elements(XmpDevelopEditor.Crs + "Look").SingleOrDefault();
            if (look == null ||
                look.Elements(XmpDevelopEditor.Crs + "Name").SingleOrDefault()?.Value != baseline.LookName ||
                look.Elements(XmpDevelopEditor.Crs + "Amount").SingleOrDefault()?.Value != "1")
            {
                return XmpDevelopPackageResult.Failure("基线 Look 结构或名称不符");
            }

            if (look.DescendantsAndSelf().Any(e =>
                    e.Name.LocalName is "UUID" or "Copyright") ||
                look.Attributes().Any(a => a.Name.LocalName is "UUID" or "Copyright"))
            {
                return XmpDevelopPackageResult.Failure("基线 Look 不得写入 UUID 或 Copyright");
            }

            foreach (var curveName in CurveNames)
            {
                var curve = description.Elements(XmpDevelopEditor.Crs + curveName).SingleOrDefault();
                var items = curve?.Elements(XmpDevelopEditor.Rdf + "Seq").SingleOrDefault()
                    ?.Elements(XmpDevelopEditor.Rdf + "li").Select(li => li.Value).ToArray();
                if (items == null || items.Length != 2 || items[0] != "0, 0" || items[1] != "255, 255")
                    return XmpDevelopPackageResult.Failure($"基线默认线性曲线 {curveName} 不符");
            }

            var pointColors = SingleSeqItems(description, "PointColors");
            if (pointColors == null || pointColors.Count != 1 ||
                pointColors[0].Split(", ").Length != 19 ||
                pointColors[0] != EmptyPointColorText())
            {
                return XmpDevelopPackageResult.Failure("基线 PointColors 空选区结构不符");
            }

            var colorVariance = SingleSeqItems(description, "ColorVariance");
            if (colorVariance == null || colorVariance.Count != 1 || colorVariance[0] != "-50.000000")
                return XmpDevelopPackageResult.Failure("基线 ColorVariance 结构不符");

            var xpackets = document.Nodes().OfType<XProcessingInstruction>()
                .Where(pi => pi.Target == "xpacket").Select(pi => pi.Data).ToList();
            if (xpackets.Count != 2 ||
                !xpackets[0].StartsWith("begin=", StringComparison.Ordinal) ||
                xpackets[1] != XpacketEndData)
            {
                return XmpDevelopPackageResult.Failure("基线缺少 xpacket 头尾标记");
            }

            var rating = XmpDevelopEditor.ReadSidecarRating(packet);
            var expectedRatingState = ratingSeed switch
            {
                null => XmpRatingState.Missing,
                -1 => XmpRatingState.Rejected,
                _ => XmpRatingState.Rated,
            };
            if (rating.State != expectedRatingState || rating.Value != ratingSeed)
                return XmpDevelopPackageResult.Failure("基线 Rating 语义与预期不符");

            if (!XmpDevelopEditor.VerifyRatingNeighborhoodAndRehearsal(packet, ratingSeed.HasValue))
            {
                return XmpDevelopPackageResult.Failure("基线 Rating 空白预算或 -1 ↔ 5 原位写预演失败");
            }

            return XmpDevelopPackageResult.Success(packet);
        }
        catch (Exception exception) when (
            exception is System.Xml.XmlException or InvalidDataException or XmpCore.XmpException or InvalidOperationException)
        {
            return XmpDevelopPackageResult.Failure($"基线解析自检失败：{exception.Message}");
        }
    }

    internal static List<KeyValuePair<string, string>> BuildExpectedScalars(string rawFileName, XmpDevelopBaseline baseline)
    {
        var scalars = new List<KeyValuePair<string, string>>
        {
            Pair("RawFileName", rawFileName),
            Pair("ProcessVersion", "15.4"),
            Pair("HasSettings", "True"),
            Pair("AlreadyApplied", "False"),
            Pair("WhiteBalance", "As Shot"),
            Pair("Temperature", XmpDevelopEditor.FormatInvariant(baseline.AsShotTemperature)),
            Pair("Tint", FormatSigned(baseline.AsShotTint)),
            Pair("CameraProfile", baseline.CameraProfile),
            Pair("Exposure2012", "0.00"),
            Pair("Contrast2012", "0"),
            Pair("Highlights2012", "0"),
            Pair("Shadows2012", "0"),
            Pair("Whites2012", "0"),
            Pair("Blacks2012", "0"),
            Pair("Texture", "0"),
            Pair("Clarity2012", "0"),
            Pair("Dehaze", "0"),
            Pair("Vibrance", "0"),
            Pair("Saturation", "0"),
            Pair("ParametricShadows", "0"),
            Pair("ParametricDarks", "0"),
            Pair("ParametricLights", "0"),
            Pair("ParametricHighlights", "0"),
            Pair("ParametricShadowSplit", "25"),
            Pair("ParametricMidtoneSplit", "50"),
            Pair("ParametricHighlightSplit", "75"),
            Pair("Sharpness", "40"),
            Pair("SharpenRadius", "+1.0"),
            Pair("SharpenDetail", "25"),
            Pair("SharpenEdgeMasking", "0"),
            Pair("LuminanceSmoothing", "0"),
            Pair("ColorNoiseReduction", "25"),
            Pair("ColorNoiseReductionDetail", "50"),
            Pair("ColorNoiseReductionSmoothness", "50"),
        };

        foreach (var prefix in new[] { "HueAdjustment", "SaturationAdjustment", "LuminanceAdjustment" })
        {
            foreach (var color in XmpDevelopEditor.HslColors)
            {
                scalars.Add(Pair(prefix + color, "0"));
            }
        }

        scalars.AddRange(
        [
            Pair("SplitToningShadowHue", "0"),
            Pair("SplitToningShadowSaturation", "0"),
            Pair("SplitToningHighlightHue", "0"),
            Pair("SplitToningHighlightSaturation", "0"),
            Pair("SplitToningBalance", "0"),
            Pair("ColorGradeMidtoneHue", "0"),
            Pair("ColorGradeMidtoneSat", "0"),
            Pair("ColorGradeShadowLum", "0"),
            Pair("ColorGradeMidtoneLum", "0"),
            Pair("ColorGradeHighlightLum", "0"),
            Pair("ColorGradeBlending", "50"),
            Pair("ColorGradeGlobalHue", "0"),
            Pair("ColorGradeGlobalSat", "0"),
            Pair("ColorGradeGlobalLum", "0"),
        ]);

        scalars.AddRange(
        [
            Pair("AutoLateralCA", "0"),
            Pair("LensProfileEnable", "1"),
            Pair("LensProfileSetup", "LensDefaults"),
            Pair("LensManualDistortionAmount", "0"),
            Pair("LensProfileDistortionScale", "100"),
            Pair("LensProfileVignettingScale", "100"),
            Pair("VignetteAmount", "0"),
            Pair("DefringePurpleAmount", "0"),
            Pair("DefringePurpleHueLo", "30"),
            Pair("DefringePurpleHueHi", "70"),
            Pair("DefringeGreenAmount", "0"),
            Pair("DefringeGreenHueLo", "40"),
            Pair("DefringeGreenHueHi", "60"),
            Pair("PerspectiveUpright", "0"),
            Pair("PerspectiveVertical", "0"),
            Pair("PerspectiveHorizontal", "0"),
            Pair("PerspectiveRotate", "0.0"),
            Pair("PerspectiveAspect", "0"),
            Pair("PerspectiveScale", "100"),
            Pair("PerspectiveX", "0.00"),
            Pair("PerspectiveY", "0.00"),
            Pair("HasCrop", "False"),
            Pair("PostCropVignetteAmount", "0"),
            Pair("GrainAmount", "0"),
            Pair("ShadowTint", "0"),
            Pair("RedHue", "0"),
            Pair("RedSaturation", "0"),
            Pair("GreenHue", "0"),
            Pair("GreenSaturation", "0"),
            Pair("BlueHue", "0"),
            Pair("BlueSaturation", "0"),
            Pair("HDREditMode", "0"),
            Pair("OverrideLookVignette", "False"),
            Pair("ToneCurveName2012", "Linear"),
        ]);
        return scalars;
    }

    private static void ValidateBaselineArguments(string rawFileName, int? rating, XmpDevelopBaseline baseline)
    {
        if (string.IsNullOrWhiteSpace(rawFileName) ||
            rawFileName is "." or ".." ||
            !string.Equals(System.IO.Path.GetFileName(rawFileName), rawFileName, StringComparison.Ordinal) ||
            string.IsNullOrEmpty(System.IO.Path.GetFileNameWithoutExtension(rawFileName)) ||
            rawFileName.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new ArgumentException("RawFileName 必须是带非空主名的纯文件名（不含路径分隔符）", nameof(rawFileName));
        }

        if (string.IsNullOrWhiteSpace(baseline.CameraProfile))
            throw new ArgumentException("CameraProfile 不能为空", nameof(baseline));
        if (string.IsNullOrWhiteSpace(baseline.LookName))
            throw new ArgumentException("LookName 不能为空", nameof(baseline));
        if (rating is < -1 or > 5)
            throw new ArgumentOutOfRangeException(nameof(rating), rating, "Rating 必须位于 -1..5");
    }

    private static XElement BuildLook(string lookName) =>
        new(
            XmpDevelopEditor.Crs + "Look",
            new XAttribute(XmpDevelopEditor.Rdf + "parseType", "Resource"),
            new XElement(XmpDevelopEditor.Crs + "Name", lookName),
            new XElement(XmpDevelopEditor.Crs + "Amount", "1"));

    private static XElement BuildLinearCurve(string name) =>
        new(
            XmpDevelopEditor.Crs + name,
            new XElement(
                XmpDevelopEditor.Rdf + "Seq",
                new XElement(XmpDevelopEditor.Rdf + "li", "0, 0"),
                new XElement(XmpDevelopEditor.Rdf + "li", "255, 255")));

    private static XElement BuildSingleItemSeq(string localName, string itemValue) =>
        new(
            XmpDevelopEditor.Crs + localName,
            new XElement(XmpDevelopEditor.Rdf + "Seq", new XElement(XmpDevelopEditor.Rdf + "li", itemValue)));

    private static List<string>? SingleSeqItems(XElement description, string localName)
    {
        var elements = description.Elements(XmpDevelopEditor.Crs + localName).ToList();
        if (elements.Count != 1) return null;
        var seqs = elements[0].Elements(XmpDevelopEditor.Rdf + "Seq").ToList();
        if (seqs.Count != 1) return null;
        return seqs[0].Elements(XmpDevelopEditor.Rdf + "li").Select(li => li.Value).ToList();
    }

    private static string EmptyPointColorText() =>
        string.Join(", ", Enumerable.Repeat("-1.000000", 19));

    private static KeyValuePair<string, string> Pair(string name, string value) =>
        new(name, value);

    private static string FormatSigned(int value) =>
        value > 0 ? "+" + XmpDevelopEditor.FormatInvariant(value) : XmpDevelopEditor.FormatInvariant(value);
}
