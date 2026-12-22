using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

internal static class XmpDevelopSidecarChecks
{
    private const string Crs = XmpDevelopNamespaces.CameraRaw;
    private const string Rdf = XmpDevelopNamespaces.Rdf;
    private const string Xmp = "http://ns.adobe.com/xap/1.0/";
    private const string RawFixtureRelative = "Fixtures/raw/A7C01489.ARW";
    private const string DevelopFixtureRelative = "Fixtures/xmp/acr19-develop-sidecar.xmp";

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("EXIF-06 调色 sidecar 编辑与本地事务写");
        string directory = Path.Combine(root, "xmp-develop-sidecar");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);

        try
        {
            TestPurePreservationAndForms(c);
            TestPureRejections(c);
            TestStructuralVerifierNegativeCases(c);
            TestWhitespaceLocatorAndRehearsal(c);
            TestBaseline(c);
            await TestRealAcrFixtureAsync(c, directory).ConfigureAwait(false);
            await TestUpdateTransactionsAsync(c, directory).ConfigureAwait(false);
            await TestCreateFromRawAsync(c, directory).ConfigureAwait(false);
            await TestUpdateVsRatingCrossConcurrencyAsync(c, directory).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void TestPurePreservationAndForms(Checks c)
    {
        byte[] original = BuildRichSidecar();
        var edits = new[]
        {
            XmpDevelopScalarEdit.Crs("Exposure2012", "+1.25"),
            XmpDevelopScalarEdit.Crs("Contrast2012", "-35"),
            XmpDevelopScalarEdit.Crs("Dehaze", "40"),
        };

        var result = XmpDevelopEditor.ApplyEdits(original, edits);
        c.True("富结构 sidecar 合并成功", result.Succeeded, result.Error ?? "");
        if (result.Packet is not { } candidate) return;

        c.True("UTF-8 无 BOM 输出", !(candidate.Length >= 3 && candidate[0] == 0xEF && candidate[1] == 0xBB && candidate[2] == 0xBF));
        c.True("共享写后自检通过", XmpDevelopEditor.VerifyEditedPacket(original, candidate, edits).Succeeded);

        var doc = XDocument.Parse(Encoding.UTF8.GetString(candidate), LoadOptions.PreserveWhitespace);
        var desc = SingleTopDescription(doc);
        var future = XNamespace.Get("https://example.invalid/future/");

        c.Equal("cam 前缀 crs 属性原地更新", "+1.25", desc.Attribute(XName.Get("Exposure2012", Crs))?.Value);
        c.Equal("非 crs 同名 Exposure2012 属性不动", "9", desc.Attribute(future + "Exposure2012")?.Value);
        var contrast = desc.Elements(XName.Get("Contrast2012", Crs)).SingleOrDefault();
        c.True("原简单元素保持元素形态且值更新", contrast != null && contrast.Value == "-35" && desc.Attribute(XName.Get("Contrast2012", Crs)) == null);
        c.Equal("缺失 crs 标量插入后生效", "40", desc.Attribute(XName.Get("Dehaze", Crs))?.Value);
        c.Equal("原 crs:Version 保留不伪造", "18.2.2", desc.Attribute(XName.Get("Version", Crs))?.Value);
        c.Equal("HasSettings 简单元素保持元素形态且为 True", "True", desc.Elements(XName.Get("HasSettings", Crs)).SingleOrDefault()?.Value);
        c.True("AlreadyApplied=False 原样保留", desc.Attribute(XName.Get("AlreadyApplied", Crs))?.Value == "False");

        var rating = XmpRatingReader.ReadPacket(candidate, XmpRatingSource.Sidecar);
        c.True("Rating 状态与值不变", rating.State == XmpRatingState.Rated && rating.Value == 3);
        c.True("非 xap 命名空间同名 Rating 属性不动", desc.Attribute(future + "Rating")?.Value == "77");
        c.True("Rating 后至少两个空白且双向原位预演通过", RatingTrailingWhitespaceAtLeastTwo(candidate));

        c.Equal("Table_ 属性值原样保留", "aB3-xYz!*#@0123456789", desc.Attribute(XName.Get("Table_0DA5471E2D7C6364EFB8266EED12326C", Crs))?.Value);
        c.Equal("Table_ 元素值原样保留", "TableElementPayload_ABC123", desc.Elements(XName.Get("Table_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", Crs)).SingleOrDefault()?.Value);

        var beforeDoc = XDocument.Parse(Encoding.UTF8.GetString(original), LoadOptions.PreserveWhitespace);
        var beforeDesc = SingleTopDescription(beforeDoc);
        c.True("FilterList 子树深度相等", XNode.DeepEquals(beforeDesc.Element(XName.Get("FilterList", Crs)), desc.Element(XName.Get("FilterList", Crs))));
        c.True("Look 及嵌套 Description/Version 深度相等", XNode.DeepEquals(beforeDesc.Element(XName.Get("Look", Crs)), desc.Element(XName.Get("Look", Crs))));
        c.True("未知命名空间结构深度相等", XNode.DeepEquals(beforeDesc.Element(future + "Struct"), desc.Element(future + "Struct")));
        c.True("顶层线性曲线保留", beforeDesc.Elements(XName.Get("ToneCurvePV2012", Crs)).Any(b => XNode.DeepEquals(b, desc.Elements(XName.Get("ToneCurvePV2012", Crs)).FirstOrDefault())));
        c.True("处理指令与注释保留", doc.Nodes().OfType<XProcessingInstruction>().Any(p => p.Target == "xpacket") && doc.Descendants().Any(e => e.Nodes().OfType<XComment>().Any()));

        byte[] noHasSettings = BuildMinimalPacket("xmp:Rating=\"1\"  ", "crs:Exposure2012=\"0\" ");
        var added = XmpDevelopEditor.ApplyEdits(
            noHasSettings,
            new[] { XmpDevelopScalarEdit.Crs("Exposure2012", "1.00") });
        c.True("原缺 HasSettings 的已有 sidecar 编辑成功并置 True",
            added.Succeeded && XDocument.Parse(Encoding.UTF8.GetString(added.Packet!)).Descendants().First(e => e.Name.LocalName == "Description").Attribute(XName.Get("HasSettings", Crs))?.Value == "True");

        byte[] elementRatingPacket = BuildMinimalPacket("", "crs:Contrast2012=\"0\"", "<xmp:Rating>5</xmp:Rating>");
        var elementResult = XmpDevelopEditor.ApplyEdits(
            elementRatingPacket,
            new[] { XmpDevelopScalarEdit.Crs("Contrast2012", "10") });
        c.True("元素形式 Rating 更新成功", elementResult.Succeeded, elementResult.Error ?? "");
        if (elementResult.Packet != null)
        {
            var r = XmpRatingReader.ReadPacket(elementResult.Packet, XmpRatingSource.Sidecar);
            c.True("元素形式 Rating 仍为 Rated 5", r.State == XmpRatingState.Rated && r.Value == 5);
            c.True("元素形式 Rating 后至少两个空白", RatingTrailingWhitespaceAtLeastTwo(elementResult.Packet));
            c.True("双向原位写预演 -1 与 5 可用",
                XmpRatingSpanLocator.TrySetValue(elementResult.Packet, -1, out _, out _) &&
                XmpRatingSpanLocator.TrySetValue(elementResult.Packet, 5, out _, out _));
        }

        byte[] missingRatingPacket = BuildMinimalPacket("", "crs:Exposure2012=\"0\" ");
        var missingEdit = XmpDevelopEditor.ApplyEdits(
            missingRatingPacket,
            new[] { XmpDevelopScalarEdit.Crs("Exposure2012", "-0.5") });
        c.True("缺 Rating sidecar 编辑成功", missingEdit.Succeeded, missingEdit.Error ?? "");
        if (missingEdit.Packet != null)
        {
            var r = XmpRatingReader.ReadPacket(missingEdit.Packet, XmpRatingSource.Sidecar);
            c.True("缺 Rating 保持 Missing 未插入",
                r.State == XmpRatingState.Missing && !XmpRatingSpanLocator.TryLocate(missingEdit.Packet, out _, out _));
        }
    }

    private static void TestPureRejections(Checks c)
    {
        var edit = new[] { XmpDevelopScalarEdit.Crs("Exposure2012", "1") };
        c.True("AlreadyApplied=True 属性输入拒绝", !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:Exposure2012=\"0\" crs:AlreadyApplied=\"True\""), edit).Succeeded);
        c.True("AlreadyApplied 小写 true 拒绝", !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:AlreadyApplied=\"true\""), edit).Succeeded);
        c.True("HasSettings=False 属性输入拒绝", !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:HasSettings=\"False\""), edit).Succeeded);
        c.True("HasSettings=False 元素输入拒绝",
            !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "", "<crs:HasSettings>False</crs:HasSettings>"), edit).Succeeded);

        c.True("非 crs 命名空间编辑拒绝",
            !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:Exposure2012=\"0\""),
                new[] { new XmpDevelopScalarEdit("https://example.invalid/", "Exposure2012", "1") }).Succeeded);
        c.True("Table_* 编辑拒绝",
            !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:Exposure2012=\"0\""),
                new[] { XmpDevelopScalarEdit.Crs("Table_ABCD", "x") }).Succeeded);
        c.True("crs:Version 显式编辑拒绝",
            !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:Version=\"18.2.2\""),
                new[] { XmpDevelopScalarEdit.Crs("Version", "19.0") }).Succeeded);
        c.True("空编辑列表拒绝", !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", ""), Array.Empty<XmpDevelopScalarEdit>()).Succeeded);
        c.True("重复目标编辑项拒绝",
            !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:Exposure2012=\"0\""),
                new[] { XmpDevelopScalarEdit.Crs("Exposure2012", "1"), XmpDevelopScalarEdit.Crs("Exposure2012", "2") }).Succeeded);

        c.True("复杂曲线目标编辑拒绝",
            !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "", "<crs:ToneCurvePV2012><rdf:Seq><rdf:li>0, 0</rdf:li></rdf:Seq></crs:ToneCurvePV2012>"),
                new[] { XmpDevelopScalarEdit.Crs("ToneCurvePV2012", "1") }).Succeeded);
        c.True("同包重复标量拒绝",
            !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:Exposure2012=\"0\"", "<crs:Exposure2012>1</crs:Exposure2012>"), edit).Succeeded);

        string twoTopDesc = $"<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?><x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"{Rdf}\"><rdf:Description rdf:about=\"\" xmlns:crs=\"{Crs}\" crs:HasSettings=\"True\" crs:AlreadyApplied=\"False\"/><rdf:Description rdf:about=\"\"/></rdf:RDF></x:xmpmeta>";
        c.True("多顶层 Description 歧义拒绝", !XmpDevelopEditor.ApplyEdits(Encoding.UTF8.GetBytes(twoTopDesc), edit).Succeeded);

        string dtdPacket = $"<!DOCTYPE x [<!ENTITY a \"b\">]><x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"{Rdf}\"><rdf:Description rdf:about=\"\" xmlns:crs=\"{Crs}\" crs:HasSettings=\"True\" crs:AlreadyApplied=\"False\"/></rdf:RDF></x:xmpmeta>";
        c.True("DOCTYPE/DTD 输入拒绝", !XmpDevelopEditor.ApplyEdits(Encoding.UTF8.GetBytes(dtdPacket), edit).Succeeded);

        c.True("Rating 值越界（Invalid）输入拒绝",
            !XmpDevelopEditor.ApplyEdits(BuildMinimalPacket("xmp:Rating=\"9\"  ", "crs:Exposure2012=\"0\""), edit).Succeeded);

        byte[] duplicateRating = BuildMinimalPacket("xmp:Rating=\"3\"  ", "xmp:Rating2=\"4\"", "", duplicateInnerRating: true);
        c.True("多 Rating 结构拒绝", !XmpDevelopEditor.ApplyEdits(duplicateRating, edit).Succeeded);
    }

    private static void TestStructuralVerifierNegativeCases(Checks c)
    {
        byte[] original = BuildRichSidecar();
        var edits = new[] { XmpDevelopScalarEdit.Crs("Contrast2012", "-10") };
        var applied = XmpDevelopEditor.ApplyEdits(original, edits);
        c.True("生成用于非目标篡改验证的基线", applied.Succeeded);
        if (applied.Packet == null) return;
        string xml = Encoding.UTF8.GetString(applied.Packet);

        byte[] Tamper(Action<XElement> mutate)
        {
            var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
            mutate(SingleTopDescription(doc));
            using var ms = new MemoryStream();
            using (var writer = System.Xml.XmlWriter.Create(ms, new System.Xml.XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false }))
                doc.Save(writer);
            return ms.ToArray();
        }

        byte[] tableTampered = Tamper(d =>
            d.Attribute(XName.Get("Table_0DA5471E2D7C6364EFB8266EED12326C", Crs))!.Value = "tampered");
        c.True("非目标 Table_* 值篡改被自检拦截", !XmpDevelopEditor.VerifyEditedPacket(original, tableTampered, edits).Succeeded);

        byte[] filterTampered = Tamper(d =>
            d.Element(XName.Get("FilterList", Crs))!.Descendants(XName.Get("FilterID", Crs)).Single().Value = "999");
        c.True("FilterList 内部值篡改被自检拦截", !XmpDevelopEditor.VerifyEditedPacket(original, filterTampered, edits).Succeeded);

        byte[] unknownTampered = Tamper(d =>
            d.Element(XName.Get("Struct", "https://example.invalid/future/"))!.Descendants(XName.Get("li", Rdf)).First().Value = "篡改");
        c.True("未知命名空间内容篡改被自检拦截", !XmpDevelopEditor.VerifyEditedPacket(original, unknownTampered, edits).Succeeded);

        byte[] ratingTampered = Tamper(d =>
            d.Attribute(XName.Get("Rating", Xmp))!.Value = "4");
        c.True("Rating 值被顺带修改被自检拦截", !XmpDevelopEditor.VerifyEditedPacket(original, ratingTampered, edits).Succeeded);

        byte[] formTampered = Tamper(d =>
        {
            var element = d.Elements(XName.Get("Contrast2012", Crs)).Single();
            string value = element.Value;
            element.Remove();
            d.SetAttributeValue(XName.Get("Contrast2012", Crs), value);
        });
        c.True("目标元素被改成属性形态被自检拦截", !XmpDevelopEditor.VerifyEditedPacket(original, formTampered, edits).Succeeded);
    }

    private static void TestWhitespaceLocatorAndRehearsal(Checks c)
    {
        var packet = BuildMinimalPacket("xmp:Rating=\"5\"", "crs:Exposure2012=\"0\"");
        c.True("初始 Rating 后 0 空白时原位改 -1 因空白不足失败", !XmpRatingSpanLocator.TrySetValue(packet, -1, out _, out _));
        bool ok = XmpRatingSpanLocator.TryNormalizeRatingWhitespace(packet, out var normalized, out string? reason);
        c.True("TryNormalizeRatingWhitespace 规范化成功", ok, reason ?? "");
        if (normalized != null)
        {
            c.True("规范化后 Rating 值不变且后有 ≥2 空白", RatingTrailingWhitespaceAtLeastTwo(normalized));
            c.True("规范化后 -1 → 5 → -1 双向预演通过",
                XmpRatingSpanLocator.TrySetValue(normalized, -1, out var neg, out _) && neg != null &&
                XmpRatingSpanLocator.TrySetValue(neg, 5, out _, out _));
        }
        c.True("缺 Rating 包规范化按无 Rating 失败",
            !XmpRatingSpanLocator.TryNormalizeRatingWhitespace(BuildMinimalPacket("", ""), out _, out _));
    }

    private static void TestBaseline(Checks c)
    {
        var baseline = new XmpDevelopBaseline("Adobe Standard", "Adobe Color", 5450, 12);
        const string rawName = "DSC00123.ARW";
        byte[] bytes = XmpDevelopBaselineBuilder.BuildPacket(rawName, 4, baseline);
        byte[] again = XmpDevelopBaselineBuilder.BuildPacket(rawName, 4, baseline);
        c.Bytes("基线两次生成字节完全确定", bytes, again);
        c.True("基线自检通过", XmpDevelopBaselineBuilder.VerifyPacket(bytes, rawName, 4, baseline).Succeeded);

        var doc = XDocument.Parse(Encoding.UTF8.GetString(bytes), LoadOptions.PreserveWhitespace);
        var desc = SingleTopDescription(doc);
        c.True("基线含 xpacket 头尾", doc.Nodes().OfType<XProcessingInstruction>().Count(p => p.Target == "xpacket") == 2);
        c.True("基线不写任何 crs:Version",
            !doc.Descendants().Any(e => e.Name == XName.Get("Version", Crs)) &&
            !doc.Descendants().SelectMany(e => e.Attributes()).Any(a => a.Name == XName.Get("Version", Crs)));
        c.Equal("基线 ProcessVersion", "15.4", desc.Attribute(XName.Get("ProcessVersion", Crs))?.Value);
        c.Equal("基线 RawFileName 取显式参数", rawName, desc.Attribute(XName.Get("RawFileName", Crs))?.Value);
        c.Equal("基线 CameraProfile", "Adobe Standard", desc.Attribute(XName.Get("CameraProfile", Crs))?.Value);
        c.Equal("基线 LookName 写入 Look 结构", "Adobe Color", desc.Element(XName.Get("Look", Crs))?.Element(XName.Get("Name", Crs))?.Value);
        c.True("基线 Look 不含 UUID/Copyright",
            desc.Element(XName.Get("Look", Crs))!.DescendantsAndSelf().All(e =>
                e.Name.LocalName is not ("UUID" or "Copyright") &&
                e.Attributes().All(a => a.Name.LocalName is not ("UUID" or "Copyright"))));
        c.Equal("基线 WhiteBalance", "As Shot", desc.Attribute(XName.Get("WhiteBalance", Crs))?.Value);
        c.Equal("基线 AsShot Temperature", "5450", desc.Attribute(XName.Get("Temperature", Crs))?.Value);
        c.Equal("基线 AsShot Tint", "+12", desc.Attribute(XName.Get("Tint", Crs))?.Value);
        c.Equal("基线基础影调默认零值", "0", desc.Attribute(XName.Get("Highlights2012", Crs))?.Value);
        c.Equal("基线 Presence 默认零值", "0", desc.Attribute(XName.Get("Dehaze", Crs))?.Value);
        c.Equal("基线 HSL 默认零值", "0", desc.Attribute(XName.Get("LuminanceAdjustmentMagenta", Crs))?.Value);
        c.Equal("基线细节默认锐化", "40", desc.Attribute(XName.Get("Sharpness", Crs))?.Value);
        c.Equal("基线镜头开关默认", "1", desc.Attribute(XName.Get("LensProfileEnable", Crs))?.Value);
        c.Equal("基线透视默认 Scale", "100", desc.Attribute(XName.Get("PerspectiveScale", Crs))?.Value);
        c.Equal("基线校准默认零值", "0", desc.Attribute(XName.Get("BlueSaturation", Crs))?.Value);

        foreach (var splitName in new[] { "SplitToningShadowHue", "SplitToningShadowSaturation", "SplitToningHighlightHue", "SplitToningHighlightSaturation", "SplitToningBalance" })
            c.Equal($"基线 {splitName} 默认零值", "0", desc.Attribute(XName.Get(splitName, Crs))?.Value);
        foreach (var gradeZero in new[] { "ColorGradeMidtoneHue", "ColorGradeMidtoneSat", "ColorGradeShadowLum", "ColorGradeMidtoneLum", "ColorGradeHighlightLum", "ColorGradeGlobalHue", "ColorGradeGlobalSat", "ColorGradeGlobalLum" })
            c.Equal($"基线 {gradeZero} 默认零值", "0", desc.Attribute(XName.Get(gradeZero, Crs))?.Value);
        c.Equal("基线 ColorGradeBlending 默认 50", "50", desc.Attribute(XName.Get("ColorGradeBlending", Crs))?.Value);
        c.Equal("基线 OverrideLookVignette=False", "False", desc.Attribute(XName.Get("OverrideLookVignette", Crs))?.Value);
        c.Equal("基线 HDREditMode=0", "0", desc.Attribute(XName.Get("HDREditMode", Crs))?.Value);

        var pointItems = desc.Element(XName.Get("PointColors", Crs))?.Element(XName.Get("Seq", Rdf))?.Elements(XName.Get("li", Rdf)).ToList();
        c.True("基线 PointColors 单 li 含 19 个 -1.000000",
            pointItems is { Count: 1 } && pointItems[0].Value.Split(", ") is { Length: 19 } values && values.All(v => v == "-1.000000"));
        var varianceItems = desc.Element(XName.Get("ColorVariance", Crs))?.Element(XName.Get("Seq", Rdf))?.Elements(XName.Get("li", Rdf)).ToList();
        c.True("基线 ColorVariance 单 li 为 -50.000000", varianceItems is { Count: 1 } && varianceItems[0].Value == "-50.000000");

        c.Equal("基线 HasSettings", "True", desc.Attribute(XName.Get("HasSettings", Crs))?.Value);
        c.Equal("基线 AlreadyApplied", "False", desc.Attribute(XName.Get("AlreadyApplied", Crs))?.Value);
        var rating4 = XmpRatingReader.ReadPacket(bytes, XmpRatingSource.Sidecar);
        c.True("基线带 Rating=4 且满足原位写预演", rating4.State == XmpRatingState.Rated && rating4.Value == 4 && RatingTrailingWhitespaceAtLeastTwo(bytes));

        byte[] rejectedBytes = XmpDevelopBaselineBuilder.BuildPacket(rawName, -1, baseline with { LookName = "Adobe Monochrome", AsShotTint = -3 });
        var rejectedSnap = XmpRatingReader.ReadPacket(rejectedBytes, XmpRatingSource.Sidecar);
        c.True("基线 rating=-1 写为 Rejected 且可双向预演",
            rejectedSnap.State == XmpRatingState.Rejected && rejectedSnap.Value == -1 &&
            XmpDevelopBaselineBuilder.VerifyPacket(rejectedBytes, rawName, -1, baseline with { LookName = "Adobe Monochrome", AsShotTint = -3 }).Succeeded &&
            XmpRatingSpanLocator.TrySetValue(rejectedBytes, 5, out _, out _));

        byte[] missingBytes = XmpDevelopBaselineBuilder.BuildPacket(rawName, null, baseline);
        c.True("基线 rating=null 保持缺失",
            XmpDevelopBaselineBuilder.VerifyPacket(missingBytes, rawName, null, baseline).Succeeded &&
            XmpRatingReader.ReadPacket(missingBytes, XmpRatingSource.Sidecar).State == XmpRatingState.Missing);

        c.ThrowsExact<ArgumentOutOfRangeException>("基线 rating=-2 拒绝", () => XmpDevelopBaselineBuilder.BuildPacket(rawName, -2, baseline));
        c.ThrowsExact<ArgumentOutOfRangeException>("基线 rating=6 拒绝", () => XmpDevelopBaselineBuilder.BuildPacket(rawName, 6, baseline));
        c.ThrowsExact<ArgumentException>("基线路径型 rawFileName 拒绝", () => XmpDevelopBaselineBuilder.BuildPacket("sub/" + rawName, 1, baseline));
    }

    private static async Task TestRealAcrFixtureAsync(Checks c, string root)
    {
        string fixturePath = ResolveRepoFile(DevelopFixtureRelative);
        byte[] sourceBytes = File.ReadAllBytes(fixturePath);
        var sourceDoc = XDocument.Parse(Encoding.UTF8.GetString(sourceBytes), LoadOptions.PreserveWhitespace);
        XNamespace xmpMM = "http://ns.adobe.com/xap/1.0/mm/";
        XNamespace crsNs = XNamespace.Get(Crs);

        c.True("入库 fixture 已去除 History/时间/Look Copyright",
            !sourceDoc.Descendants(xmpMM + "History").Any() &&
            !sourceDoc.Descendants(crsNs + "Copyright").Any() &&
            !sourceDoc.Descendants().SelectMany(e => e.Attributes()).Any(a => a.Name.LocalName is "Copyright" or "CreateDate" or "ModifyDate" or "DateTimeOriginal" or "DateCreated"));
        c.Equal("入库 fixture RawFileName 为 Fixture.ARW", "Fixture.ARW", SingleTopDescription(sourceDoc).Attribute(crsNs + "RawFileName")?.Value);
        var sourceRating = XmpRatingReader.ReadPacket(sourceBytes, XmpRatingSource.Sidecar);
        c.True("入库 fixture 初始 Rating=3", sourceRating.State == XmpRatingState.Rated && sourceRating.Value == 3);

        string folderPath = Path.Combine(root, "fixture-tx");
        Directory.CreateDirectory(folderPath);
        string copyPath = Path.Combine(folderPath, "Sample.xmp");
        File.Copy(fixturePath, copyPath, overwrite: true);
        var copyRef = new LocalFileRef(copyPath);

        var beforeDoc = XDocument.Parse(Encoding.UTF8.GetString(sourceBytes), LoadOptions.PreserveWhitespace);
        var beforeDesc = SingleTopDescription(beforeDoc);
        var beforeTables = SnapshotTablePayloads(sourceBytes);
        string[] SnapshotCompressedReferences(XDocument d) => d.Descendants()
            .SelectMany(e => e.Attributes().Where(a => a.Name == crsNs + "CompressedSettings").Select(a => a.Value)
                .Concat(e.Name == crsNs + "CompressedSettings" ? new[] { e.Value } : Array.Empty<string>()))
            .ToArray();
        var beforeCompressedRefs = SnapshotCompressedReferences(sourceDoc);
        c.True("fixture 含 CompressedSettings 引用且引用不改 Table", beforeCompressedRefs.Length > 0 && !beforeCompressedRefs.Any(r => r != "0DA5471E2D7C6364EFB8266EED12326C" && r.Length > 0));
        string beforeCompatible = beforeDesc.Attribute(crsNs + "CompatibleVersion")?.Value ?? "";
        string? ReadOriginalDigest(XDocument d) => d.Descendants()
            .Select(e => e.Attribute(crsNs + "OriginalInstanceDigest")?.Value ?? (e.Name == crsNs + "OriginalInstanceDigest" ? e.Value : null))
            .FirstOrDefault(v => v != null);
        string? beforeOriginalDigest = ReadOriginalDigest(sourceDoc);
        c.True("fixture 保留已脱敏的 OriginalInstanceDigest 值", beforeOriginalDigest != null);

        var writer = new XmpDevelopSidecarWriter();
        var edits = new[]
        {
            XmpDevelopScalarEdit.Crs("Exposure2012", "+0.85"),
            XmpDevelopScalarEdit.Crs("Contrast2012", "-15"),
            XmpDevelopScalarEdit.Crs("Dehaze", "+18"),
            XmpDevelopScalarEdit.Crs("HueAdjustmentRed", "12"),
            XmpDevelopScalarEdit.Crs("SaturationAdjustmentMagenta", "-22"),
            XmpDevelopScalarEdit.Crs("LuminanceAdjustmentBlue", "8"),
        };
        var merged = await writer.UpdateAsync(copyRef, edits);
        c.True("真实脱敏 fixture 合并 Exposure/Contrast/Dehaze/HSL 落盘成功", File.ReadAllBytes(copyPath).AsSpan().SequenceEqual(merged.Packet));
        c.True("真实脱敏 fixture 更新后共享自检通过", XmpDevelopEditor.VerifyEditedPacket(sourceBytes, merged.Packet, edits).Succeeded);

        var afterDoc = XDocument.Parse(Encoding.UTF8.GetString(merged.Packet), LoadOptions.PreserveWhitespace);
        var afterDesc = SingleTopDescription(afterDoc);
        var afterTables = SnapshotTablePayloads(merged.Packet);
        c.True("fixture 所有 Table_* 值 SHA-256 不变", beforeTables.Count > 0 && beforeTables.SequenceEqual(afterTables));
        c.True("fixture CompressedSettings 引用不变", beforeCompressedRefs.SequenceEqual(SnapshotCompressedReferences(afterDoc)));
        c.True("fixture FilterList 完整保留", XNode.DeepEquals(beforeDesc.Element(crsNs + "FilterList"), afterDesc.Element(crsNs + "FilterList")));
        c.True("fixture Look 完整保留", XNode.DeepEquals(beforeDesc.Element(crsNs + "Look"), afterDesc.Element(crsNs + "Look")));
        c.Equal("fixture CompatibleVersion 保留", beforeCompatible, afterDesc.Attribute(crsNs + "CompatibleVersion")?.Value);
        c.Equal("fixture OriginalInstanceDigest 合并后不变", beforeOriginalDigest, ReadOriginalDigest(afterDoc));
        c.True("fixture Look Copyright 未被恢复", !afterDoc.Descendants(crsNs + "Copyright").Any());
        var afterRating = XmpRatingReader.ReadPacket(merged.Packet, XmpRatingSource.Sidecar);
        c.True("fixture 合并后 Rating 仍为 Rated 3", afterRating.State == XmpRatingState.Rated && afterRating.Value == 3);

        // 真实 ContainerRatingStore 做 -1 → 5 原位写，核对 crs 全量属性/简单元素完全不变。
        IXmpRatingStore store = new ContainerRatingStore(copyRef, new XmpFileContainerAdapter(), XmpRatingSource.Sidecar);
        var crsBeforeRating = SnapshotCrs(merged.Packet);
        var toRejected = await store.WriteAsync(-1, safeMode: true);
        byte[] afterNegOneBytes = File.ReadAllBytes(copyPath);
        c.True("ContainerRatingStore -1 原位写成功", toRejected.Failure == null && toRejected.After.State == XmpRatingState.Rejected && toRejected.After.Value == -1);
        c.True("原位写 -1 后全部 crs 属性与简单元素值不变", crsBeforeRating.SequenceEqual(SnapshotCrs(afterNegOneBytes)));

        var toFive = await store.WriteAsync(5, safeMode: true);
        byte[] afterFiveBytes = File.ReadAllBytes(copyPath);
        c.True("ContainerRatingStore -1→5 原位写成功", toFive.Failure == null && toFive.After.State == XmpRatingState.Rated && toFive.After.Value == 5);
        c.True("原位写 5 后全部 crs 属性与简单元素值不变", crsBeforeRating.SequenceEqual(SnapshotCrs(afterFiveBytes)));
        c.True("原位写 5 后 Rating 仍可双向写", XmpRatingSpanLocator.TrySetValue(afterFiveBytes, -1, out _, out _));
    }

    private static async Task TestUpdateTransactionsAsync(Checks c, string root)
    {
        var writer = new XmpDevelopSidecarWriter();
        string folderPath = Path.Combine(root, "update-tx");
        Directory.CreateDirectory(folderPath);

        string rawPath = Path.Combine(folderPath, "A.ARW");
        byte[] rawBytes = Encoding.UTF8.GetBytes("RAW-SHOULD-NEVER-CHANGE-").Concat(new byte[] { 0, 1, 2, 3 }).ToArray();
        File.WriteAllBytes(rawPath, rawBytes);
        File.WriteAllBytes(Path.Combine(folderPath, "A.xmp"), XmpDevelopBaselineBuilder.BuildPacket("A.ARW", 3, new XmpDevelopBaseline("Adobe Standard", "Adobe Color", 5300, 12)));
        string sidecarPath = Path.Combine(folderPath, "A.xmp");
        byte[] sidecarAfterCreate = File.ReadAllBytes(sidecarPath);

        var updateEdits = new[] { XmpDevelopScalarEdit.Crs("Exposure2012", "+0.75"), XmpDevelopScalarEdit.Crs("Dehaze", "25") };
        var updated = await writer.UpdateAsync(new LocalFileRef(sidecarPath), updateEdits);
        c.True("原子更新返回 Created=false", !updated.Created);
        c.Bytes("更新后磁盘字节等于结果回读包", updated.Packet, File.ReadAllBytes(sidecarPath));
        c.True("更新后完整编辑自检通过", XmpDevelopEditor.VerifyEditedPacket(sidecarAfterCreate, updated.Packet, updateEdits).Succeeded);
        c.True("更新后 Rating 与磁盘上 -1↔5 原位预演可用",
            XmpRatingReader.ReadPacket(updated.Packet, XmpRatingSource.Sidecar).Value == 3 &&
            XmpRatingSpanLocator.TrySetValue(updated.Packet, -1, out _, out _) &&
            XmpRatingSpanLocator.TrySetValue(updated.Packet, 5, out _, out _));
        c.Bytes("更新后原 RAW 字节未变", rawBytes, File.ReadAllBytes(rawPath));
        c.NoTempArtifacts("原子更新无 .tmp/.bak 残留", folderPath);
        c.Equal("写事务完成后 DiskWriteTracker 归零", 0, DiskWriteTracker.ActiveCount);

        // UpdateAsync 只接受 .xmp 文件名。
        byte[] rawBeforeUpdateReject = File.ReadAllBytes(rawPath);
        await c.StorageFailsAsync("UpdateAsync 拒绝非 .xmp 扩展名", StorageError.InvalidName, () => writer.UpdateAsync(new LocalFileRef(rawPath), updateEdits));
        c.Bytes("非 .xmp 拒绝后文件零修改", rawBeforeUpdateReject, File.ReadAllBytes(rawPath));
        string txtPath = Path.Combine(folderPath, "NotXmp.txt");
        File.WriteAllBytes(txtPath, BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:HasSettings=\"True\" crs:AlreadyApplied=\"False\""));
        byte[] txtBefore = File.ReadAllBytes(txtPath);
        await c.StorageFailsAsync("UpdateAsync 拒绝 .txt 承载 XMP", StorageError.InvalidName, () => writer.UpdateAsync(new LocalFileRef(txtPath), updateEdits));
        c.Bytes(".txt 承载 XMP 拒绝后字节不变", txtBefore, File.ReadAllBytes(txtPath));

        // 缺 Rating 的已有 sidecar 更新保持 Missing。
        File.WriteAllBytes(Path.Combine(folderPath, "B.xmp"), BuildMinimalPacket("", "crs:Exposure2012=\"0\" crs:HasSettings=\"True\" crs:AlreadyApplied=\"False\""));
        var bUpdated = await writer.UpdateAsync(new LocalFileRef(Path.Combine(folderPath, "B.xmp")), new[] { XmpDevelopScalarEdit.Crs("Exposure2012", "2") });
        c.True("已有缺 Rating sidecar 更新后仍 Missing", XmpRatingReader.ReadPacket(bUpdated.Packet, XmpRatingSource.Sidecar).State == XmpRatingState.Missing);

        File.WriteAllBytes(Path.Combine(folderPath, "C.xmp"), BuildMinimalPacket("xmp:Rating=\"1\"  ", "crs:Exposure2012=\"0\" crs:AlreadyApplied=\"True\""));
        string cPath = Path.Combine(folderPath, "C.xmp");
        byte[] cBefore = File.ReadAllBytes(cPath);
        await c.StorageFailsAsync("AlreadyApplied=True 写器拒绝且报 Unsupported", StorageError.Unsupported, () => writer.UpdateAsync(new LocalFileRef(cPath), updateEdits));
        c.Bytes("AlreadyApplied=True 拒绝后文件零修改", cBefore, File.ReadAllBytes(cPath));

        // 同 revision 外部内容变化（大小与 mtime 完全不变）在写前全包复核被拦截，零写。
        string dPath = Path.Combine(folderPath, "D.xmp");
        byte[] dOriginal = BuildMinimalPacket("xmp:Rating=\"2\"  ", "crs:Exposure2012=\"0\" crs:HasSettings=\"True\" crs:AlreadyApplied=\"False\"");
        File.WriteAllBytes(dPath, dOriginal);
        var dInner = new LocalFileRef(dPath);
        byte[] externalSameLength = (byte[])dOriginal.Clone();
        int markerIndex = Encoding.UTF8.GetString(externalSameLength).IndexOf("\"0\"", StringComparison.Ordinal);
        externalSameLength[markerIndex + 1] = (byte)'9';
        DateTime originalMtime = File.GetLastWriteTimeUtc(dPath);
        int openCount = 0;
        var externalWrapper = new ScriptedFileRef(dInner)
        {
            OnOpenRead = () =>
            {
                int call = ++openCount;
                if (call == 2)
                {
                    File.WriteAllBytes(dPath, externalSameLength);
                    File.SetLastWriteTimeUtc(dPath, originalMtime);
                }
            },
        };
        var dPropsBefore = await dInner.GetBasicPropertiesAsync();
        await c.StorageFailsAsync("同 revision 外部内容变化报 ChangedExternally", StorageError.ChangedExternally, () => writer.UpdateAsync(externalWrapper, updateEdits));
        var dPropsAfter = await dInner.GetBasicPropertiesAsync();
        c.True("外部篡改前后 Size/mtime revision 一致",
            dPropsBefore.Revision!.Value.Matches(dPropsAfter.Revision!.Value, TimeSpan.Zero));
        c.Bytes("外部变化被保留未被调色覆盖", externalSameLength, File.ReadAllBytes(dPath));
        c.Equal("同 revision 外部变化未调用 AtomicWriteAsync", 0, externalWrapper.AtomicWriteCalls);

        await c.StorageFailsAsync("AtomicReplace 不支持时零写失败", StorageError.Unsupported, () => writer.UpdateAsync(
            new ScriptedFileRef(dInner) { CapabilitiesOverride = new StorageCapabilities { AtomicReplace = StorageCapability.Unsupported, CreateChild = StorageCapability.Supported, Delete = StorageCapability.Supported } },
            updateEdits));
        await c.StorageFailsAsync("非本地路径（SAF/远端）更新拒绝", StorageError.Unsupported, () => writer.UpdateAsync(
            new ScriptedFileRef(dInner) { FakeNonLocal = true }, updateEdits));
        c.Bytes("能力拒绝后磁盘字节未变", externalSameLength, File.ReadAllBytes(dPath));

        string ePath = Path.Combine(folderPath, "E.xmp");
        byte[] eOriginal = BuildMinimalPacket("xmp:Rating=\"4\"  ", "crs:Exposure2012=\"0\" crs:HasSettings=\"True\" crs:AlreadyApplied=\"False\"");
        File.WriteAllBytes(ePath, eOriginal);
        bool tamperNextRead = false;
        var verifyFailWrapper = new ScriptedFileRef(new LocalFileRef(ePath))
        {
            AfterAtomicWrite = () =>
            {
                tamperNextRead = true;
                return Task.CompletedTask;
            },
            CorruptReadOnce = () =>
            {
                if (!tamperNextRead) return Task.FromResult<byte[]?>(null);
                tamperNextRead = false;
                var corrupt = (byte[])eOriginal.Clone();
                corrupt[corrupt.Length / 2] = (byte)'#';
                return Task.FromResult<byte[]?>(corrupt);
            },
        };
        await c.StorageFailsAsync("写后回读不一致触发补偿并抛 StorageException", StorageError.IoError, () => writer.UpdateAsync(verifyFailWrapper, updateEdits));
        c.Bytes("补偿后磁盘恢复原始完整字节", eOriginal, File.ReadAllBytes(ePath));
        c.Equal("写与补偿各走一次原子写", 2, verifyFailWrapper.AtomicWriteCalls);

        string fPath = Path.Combine(folderPath, "F.xmp");
        File.WriteAllBytes(fPath, eOriginal);
        byte[] externalNewContent = Encoding.UTF8.GetBytes("EXTERNAL-NEWER-VERSION");
        var externalAfterWrite = new ScriptedFileRef(new LocalFileRef(fPath))
        {
            AfterAtomicWrite = () =>
            {
                File.WriteAllBytes(fPath, externalNewContent);
                return Task.CompletedTask;
            },
        };
        await c.StorageFailsAsync("写后外部再改文件报 ChangedExternally", StorageError.ChangedExternally, () => writer.UpdateAsync(externalAfterWrite, updateEdits));
        c.Bytes("外部新内容不被补偿覆盖", externalNewContent, File.ReadAllBytes(fPath));

        // 并发 8 路更新同一 sidecar 的不同字段：物理锁内读-改-写不丢更新、不破坏 Rating。
        string gPath = Path.Combine(folderPath, "G.xmp");
        File.WriteAllBytes(gPath, BuildMinimalPacket("xmp:Rating=\"5\"  ", "crs:HasSettings=\"True\" crs:AlreadyApplied=\"False\""));
        string[] fields = ["Exposure2012", "Contrast2012", "Highlights2012", "Shadows2012", "Whites2012", "Blacks2012", "Vibrance", "Texture"];
        await Task.WhenAll(fields.Select((field, index) => Task.Run(async () =>
        {
            await writer.UpdateAsync(new LocalFileRef(gPath), new[] { XmpDevelopScalarEdit.Crs(field, (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)) });
        })));
        byte[] gFinal = File.ReadAllBytes(gPath);
        var gDesc = SingleTopDescription(XDocument.Parse(Encoding.UTF8.GetString(gFinal)));
        bool allFieldsPresent = fields.Select((field, index) => (field, expected: (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .All(pair => gDesc.Attribute(XName.Get(pair.field, Crs))?.Value == pair.expected);
        c.True("8 路并发不同字段更新全部保留无丢失", allFieldsPresent);
        c.True("并发更新后 Rating 仍为 Rated 5 且可原位写", XmpRatingReader.ReadPacket(gFinal, XmpRatingSource.Sidecar).Value == 5 && XmpRatingSpanLocator.TrySetValue(gFinal, -1, out _, out _));
        c.Equal("全部并发写后 DiskWriteTracker 归零", 0, DiskWriteTracker.ActiveCount);
    }

    private static async Task TestCreateFromRawAsync(Checks c, string root)
    {
        var writer = new XmpDevelopSidecarWriter();
        var baseline = new XmpDevelopBaseline("Adobe Standard", "Adobe Color", 5450, 10);
        string rawFixture = ResolveRepoFile(RawFixtureRelative);

        string createDir = Path.Combine(root, "create-from-raw");
        Directory.CreateDirectory(createDir);
        string firstRawPath = CopyTo(rawFixture, Path.Combine(createDir, "a", "A.ARW"));
        string firstRawSha = Sha256OfFile(firstRawPath);
        var rawRef = new LocalFileRef(firstRawPath);
        var embeddedBefore = await XmpRatingReader.ReadAsync(rawRef);
        c.True("A7C01489 副本内嵌 Rating 初值为 0 星", embeddedBefore.State == XmpRatingState.Rated && embeddedBefore.Value == 0);

        var created = await writer.CreateAsync(rawRef, baseline);
        string sidecarPath = Path.Combine(Path.GetDirectoryName(firstRawPath)!, "A.xmp");
        c.True("CreateAsync(IFileRef) 新建返回 Created 且 sidecar 存在", created.Created && File.Exists(sidecarPath));
        c.True("sidecar Rating 播种当前内嵌 0 星", created.Rating.State == XmpRatingState.Rated && created.Rating.Value == 0);
        c.True("新建基线自检（rawFileName/rating=0）通过",
            XmpDevelopBaselineBuilder.VerifyPacket(created.Packet, "A.ARW", 0, baseline).Succeeded);
        c.Equal("新建 sidecar 的 RawFileName 为真实文件名 A.ARW", "A.ARW", SingleTopDescription(XDocument.Parse(Encoding.UTF8.GetString(created.Packet))).Attribute(XName.Get("RawFileName", Crs))?.Value);
        c.Equal("新建后原 RAW SHA-256 不变", firstRawSha, Sha256OfFile(firstRawPath));

        await c.StorageFailsAsync("sidecar 已存在时 CreateAsync 报 ChangedExternally 不覆盖", StorageError.ChangedExternally, () => writer.CreateAsync(rawRef, baseline));
        c.True("重复新建失败后 sidecar 字节不变", File.ReadAllBytes(sidecarPath).AsSpan().SequenceEqual(created.Packet));

        // 播种当前内嵌 5 星与 -1 拒绝星：先用真实内嵌 ContainerRatingStore 写入，再 CreateAsync。
        string secondRawPath = CopyTo(rawFixture, Path.Combine(createDir, "b", "B.ARW"));
        var secondRawRef = new LocalFileRef(secondRawPath);
        var embeddedStore = new ContainerRatingStore(secondRawRef, new TiffXmpContainerAdapter(), XmpRatingSource.Embedded);
        var writeFive = await embeddedStore.WriteAsync(5, safeMode: true);
        c.True("RAW 副本内嵌预写 5 星成功", writeFive.Failure == null && writeFive.After.Value == 5);
        string secondRawSha = Sha256OfFile(secondRawPath);
        var createdFive = await writer.CreateAsync(secondRawRef, baseline);
        c.True("CreateAsync 播种内嵌 5 星且 RAW SHA 不变",
            createdFive.Rating.State == XmpRatingState.Rated && createdFive.Rating.Value == 5 && Sha256OfFile(secondRawPath) == secondRawSha);

        // 锁内读取证明：先占住 RAW StorageId 物理锁，在持锁期间改内嵌 Rating 后再放锁，CreateAsync 必须读到新值。
        string lockRawPath = CopyTo(rawFixture, Path.Combine(createDir, "lock", "LockSeed.ARW"));
        var lockRawRef = new LocalFileRef(lockRawPath);
        string lockSidecarPath = Path.Combine(Path.GetDirectoryName(lockRawPath)!, "LockSeed.xmp");
        var rawOnlyLock = await StorageWriteLock.AcquireAsync(new[] { lockRawRef.StorageId }, CancellationToken.None);
        Task<XmpDevelopSidecarWriteResult>? createTask = null;
        try
        {
            createTask = Task.Run(() => writer.CreateAsync(lockRawRef, baseline));
            await Task.Delay(150);
            c.True("持有 RAW 物理锁期间 CreateAsync 阻塞等待", !createTask.IsCompleted);
            var midStore = new ContainerRatingStore(lockRawRef, new TiffXmpContainerAdapter(), XmpRatingSource.Embedded);
            var midWrite = await midStore.WriteAsync(3, safeMode: true);
            c.True("持锁测试窗口内内嵌改为 3 星成功", midWrite.Failure == null && midWrite.After.Value == 3);
        }
        finally
        {
            rawOnlyLock.Dispose();
        }

        if (createTask != null)
        {
            var lockedResult = await createTask.WaitAsync(TimeSpan.FromSeconds(30));
            c.True("CreateAsync 在锁释放后读取锁内最新内嵌 3 星播种",
                lockedResult.Rating.State == XmpRatingState.Rated && lockedResult.Rating.Value == 3 &&
                File.Exists(lockSidecarPath) &&
                XmpRatingReader.ReadPacket(File.ReadAllBytes(lockSidecarPath), XmpRatingSource.Sidecar).Value == 3);
        }

        // 非 DNG / 非 RAW / 非本地拒绝。
        string dngPath = Path.Combine(createDir, "Fake.DNG");
        byte[] dngBytes = Encoding.UTF8.GetBytes("DUMMY-DNG-BYTES");
        File.WriteAllBytes(dngPath, dngBytes);
        await c.StorageFailsAsync("CreateAsync 拒绝 DNG 扩展名", StorageError.Unsupported, () => writer.CreateAsync(new LocalFileRef(dngPath), baseline));
        c.True("DNG 拒绝后未建 sidecar 且 DNG 字节不变", !File.Exists(Path.Combine(createDir, "Fake.xmp")) && File.ReadAllBytes(dngPath).AsSpan().SequenceEqual(dngBytes));

        string jpgPath = Path.Combine(createDir, "Fake.JPG");
        File.WriteAllBytes(jpgPath, dngBytes);
        await c.StorageFailsAsync("CreateAsync 拒绝非 RAW（JPG）扩展名", StorageError.Unsupported, () => writer.CreateAsync(new LocalFileRef(jpgPath), baseline));
        c.True("JPG 拒绝后未建 sidecar", !File.Exists(Path.Combine(createDir, "Fake.xmp")));

        await c.StorageFailsAsync("CreateAsync 拒绝非本地 RAW 引用", StorageError.Unsupported, () =>
            writer.CreateAsync(new ScriptedFileRef(rawRef) { FakeNonLocal = true }, baseline));

        // 新建后写后校验失败：只清理本次新建文件。
        string createFailDir = Path.Combine(createDir, "create-fail");
        string failRawPath = CopyTo(rawFixture, Path.Combine(createFailDir, "FailRaw.ARW"));
        File.WriteAllBytes(Path.Combine(createFailDir, "Keep.txt"), Encoding.UTF8.GetBytes("keep"));
        bool tamperCreatedRead = true;
        var failFolder = new ScriptedFolderRef(new LocalFolderRef(createFailDir))
        {
            WrapFile = inner => new ScriptedFileRef(inner)
            {
                CorruptReadOnce = () =>
                {
                    if (!tamperCreatedRead) return Task.FromResult<byte[]?>(null);
                    tamperCreatedRead = false;
                    return Task.FromResult<byte[]?>(Encoding.UTF8.GetBytes("CORRUPTED-READBACK"));
                },
            },
        };
        var failRawWrapper = new ScriptedFileRef(new LocalFileRef(failRawPath)) { ParentOverride = failFolder };
        await c.StorageFailsAsync("新建后回读失败返回 StorageException", StorageError.IoError, () => writer.CreateAsync(failRawWrapper, baseline));
        c.True("新建失败后本次新建 sidecar 已删除", !File.Exists(Path.Combine(createFailDir, "FailRaw.xmp")));
        c.True("新建失败清理不动目录既有文件", File.Exists(Path.Combine(createFailDir, "Keep.txt")));

        // 与 RatingService 的两个确定顺序 + 并发顺序测试。
        string ratingBase = Path.Combine(createDir, "rating-order");
        string beforeRaw = CopyTo(rawFixture, Path.Combine(ratingBase, "before", "O1.ARW"));
        var beforeImage = new ImageFile(new LocalFileRef(beforeRaw));
        var beforeGroup = PhotoGroupMap.Build([beforeImage], false, RawRules()).GroupFor(beforeImage)!;
        var ratingService1 = new RatingService();
        var beforeWrite = await ratingService1.SetRatingAsync(beforeGroup, 4, true);
        c.True("先评分后新建：RatingService 先写 RAW 4 星", beforeWrite.IsApplied, beforeWrite.FailureReason ?? "");
        var createAfterRating = await writer.CreateAsync(beforeImage.File, baseline);
        c.True("先评分后新建：sidecar 播种最新内嵌 4 星", createAfterRating.Rating.State == XmpRatingState.Rated && createAfterRating.Rating.Value == 4);

        string afterRaw = CopyTo(rawFixture, Path.Combine(ratingBase, "after", "O2.ARW"));
        var afterImage = new ImageFile(new LocalFileRef(afterRaw));
        var afterGroup = PhotoGroupMap.Build([afterImage], false, RawRules()).GroupFor(afterImage)!;
        var createFirst = await writer.CreateAsync(afterImage.File, baseline);
        c.True("先新建后评分：初建播种内嵌 0 星", createFirst.Rating.Value == 0);
        var afterRatingWrite = await new RatingService().SetRatingAsync(afterGroup, 4, true);
        var embeddedAfterRating = await XmpRatingReader.ReadAsync(afterImage.File);
        var sidecarAfterRating = await XmpRatingReader.ReadSidecarAsync(afterImage.File);
        c.True("先新建后评分：RatingService 同写内嵌与新 sidecar 为 4",
            afterRatingWrite.IsApplied &&
            embeddedAfterRating.Value == 4 && sidecarAfterRating is { Value: 4 } && sidecarAfterRating.Value.State == XmpRatingState.Rated);

        for (int round = 0; round < 4; round++)
        {
            string concDir = Path.Combine(ratingBase, "concurrent", round.ToString(System.Globalization.CultureInfo.InvariantCulture));
            string concRaw = CopyTo(rawFixture, Path.Combine(concDir, $"C{round}.ARW"));
            var concFile = new LocalFileRef(concRaw);
            var concImage = new ImageFile(concFile);
            var concGroup = PhotoGroupMap.Build([concImage], false, RawRules()).GroupFor(concImage)!;
            await Task.WhenAll(
                new RatingService().SetRatingAsync(concGroup, 4, true),
                writer.CreateAsync(concFile, baseline));

            var concEmbedded = await XmpRatingReader.ReadAsync(concFile);
            var concSidecar = await XmpRatingReader.ReadSidecarAsync(concFile);
            c.True($"并发第 {round} 轮：内嵌与新 sidecar Rating 收敛一致为 4 且无冲突",
                concEmbedded.State == XmpRatingState.Rated && concEmbedded.Value == 4 &&
                concSidecar is { State: XmpRatingState.Rated, Value: 4 });
            byte[] concSidecarBytes = File.ReadAllBytes(Path.Combine(concDir, $"C{round}.xmp"));
            c.True($"并发第 {round} 轮：sidecar 结构有效且仍可双向原位写",
                SingleTopDescription(XDocument.Parse(Encoding.UTF8.GetString(concSidecarBytes))).Attribute(XName.Get("ProcessVersion", Crs))?.Value == "15.4" &&
                XmpRatingSpanLocator.TrySetValue(concSidecarBytes, -1, out _, out _) &&
                XmpRatingSpanLocator.TrySetValue(concSidecarBytes, 5, out _, out _));
            // RatingService 若改写了 RAW 内嵌 XMP，非 XMP 区完整性由 SafeMode 保证；此处确认 RAW 仍可正常解析内嵌且无 TIFF 损坏。
            c.True($"并发第 {round} 轮：RAW 内嵌 XMP 目录唯一且可读",
                (await XmpRatingReader.ProbeEmbeddedAsync(concFile)).XmpDirectoryCount == 1);
        }
        c.Equal("评分与调色并发交错后 DiskWriteTracker 归零", 0, DiskWriteTracker.ActiveCount);
    }

    private static async Task TestUpdateVsRatingCrossConcurrencyAsync(Checks c, string root)
    {
        string crossDir = Path.Combine(root, "cross-inode");
        Directory.CreateDirectory(crossDir);
        string rawFixture = ResolveRepoFile(RawFixtureRelative);
        string xmpFixture = ResolveRepoFile(DevelopFixtureRelative);
        byte[] fixtureOriginal = File.ReadAllBytes(xmpFixture);
        var expectedTableHashes = SnapshotTablePayloads(fixtureOriginal);
        var fixtureDoc = XDocument.Parse(Encoding.UTF8.GetString(fixtureOriginal), LoadOptions.PreserveWhitespace);
        var expectedFilterList = SingleTopDescription(fixtureDoc).Element(XName.Get("FilterList", Crs));
        var expectedLook = SingleTopDescription(fixtureDoc).Element(XName.Get("Look", Crs));

        string rawPath = CopyTo(rawFixture, Path.Combine(crossDir, "Shot.ARW"));
        string sidecarPath = CopyTo(xmpFixture, Path.Combine(crossDir, "Shot.xmp"));
        var rawRef = new LocalFileRef(rawPath);
        var image = new ImageFile(rawRef);
        var group = PhotoGroupMap.Build([image], false, RawRules()).GroupFor(image)!;
        var writer = new XmpDevelopSidecarWriter();
        var ratingService = new RatingService();

        // 持有一个打开的旧文件句柄：原子替换发生后它仍指向被换下的旧 inode，用于直接证明跨 inode 路径替换。
        using var oldHandle = new FileStream(sidecarPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long oldHandleLength = oldHandle.Length;

        var developErrors = new List<Exception>();
        object errorGate = new();
        int completedDevelopWrites = 0;
        var ratingResults = new List<RatingWriteResult>();
        const int rounds = 8;
        string lastExposure = "+0.75";

        for (int round = 0; round < rounds; round++)
        {
            lastExposure = round % 2 == 0 ? "+0.75" : "+10.25";
            var edits = new[]
            {
                XmpDevelopScalarEdit.Crs("Exposure2012", lastExposure),
                XmpDevelopScalarEdit.Crs("Contrast2012", "-12"),
                XmpDevelopScalarEdit.Crs("Dehaze", "+24"),
                XmpDevelopScalarEdit.Crs("SaturationAdjustmentMagenta", "-20"),
            };

            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = new List<Task>();

            tasks.Add(Task.Run(async () =>
            {
                await startGate.Task.ConfigureAwait(false);
                var result = await ratingService.SetRatingAsync(group, 4, safeMode: true).ConfigureAwait(false);
                lock (errorGate) ratingResults.Add(result);
            }));

            for (int worker = 0; worker < 4; worker++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    await startGate.Task.ConfigureAwait(false);
                    try
                    {
                        var result = await writer.UpdateAsync(new LocalFileRef(sidecarPath), edits).ConfigureAwait(false);
                        Interlocked.Increment(ref completedDevelopWrites);
                        _ = result;
                    }
                    catch (Exception exception)
                    {
                        lock (errorGate) developErrors.Add(exception);
                    }
                }));
            }

            startGate.TrySetResult();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        string firstError = string.Empty;
        lock (errorGate) firstError = developErrors.FirstOrDefault()?.ToString() ?? string.Empty;
        c.True("交叉并发 32 次 UpdateAsync 全部成功且无异常", developErrors.Count == 0 && completedDevelopWrites == rounds * 4, firstError);
        c.True("所有评分结果仅含 Applied/NoChange/Superseded（无 Partial/RolledBack）",
            ratingResults.Count == rounds &&
            ratingResults.All(r => r.Outcome is RatingWriteOutcome.Applied or RatingWriteOutcome.NoChange or RatingWriteOutcome.Superseded),
            string.Join(", ", ratingResults.Select(r => r.Outcome.ToString())));

        byte[] finalSidecarBytes = File.ReadAllBytes(sidecarPath);
        oldHandle.Position = 0;
        using var oldMemory = new MemoryStream();
        await oldHandle.CopyToAsync(oldMemory);
        byte[] oldHandleBytes = oldMemory.ToArray();
        c.True("跨 inode 证明：持留旧句柄仍指向替换前 inode 内容，当前路径已是原子替换后的新 inode",
            completedDevelopWrites > 0 && oldHandle.Length == oldHandleLength &&
            !oldHandleBytes.AsSpan().SequenceEqual(finalSidecarBytes));

        var finalEmbedded = await XmpRatingReader.ReadAsync(rawRef);
        var finalSidecarSnapshot = await XmpRatingReader.ReadSidecarAsync(rawRef);
        c.True("最终内嵌与 sidecar Rating 均为 Rated 4",
            finalEmbedded.State == XmpRatingState.Rated && finalEmbedded.Value == 4 &&
            finalSidecarSnapshot is { State: XmpRatingState.Rated, Value: 4 });

        var finalDoc = XDocument.Parse(Encoding.UTF8.GetString(finalSidecarBytes), LoadOptions.PreserveWhitespace);
        var finalDesc = SingleTopDescription(finalDoc);
        c.Equal("并发后 Exposure2012 为最后设定值", lastExposure, finalDesc.Attribute(XName.Get("Exposure2012", Crs))?.Value);
        c.Equal("并发后 Contrast2012 为设定值", "-12", finalDesc.Attribute(XName.Get("Contrast2012", Crs))?.Value);
        c.Equal("并发后 Dehaze 为设定值", "+24", finalDesc.Attribute(XName.Get("Dehaze", Crs))?.Value);
        c.Equal("并发后 HSL SaturationAdjustmentMagenta 为设定值", "-20", finalDesc.Attribute(XName.Get("SaturationAdjustmentMagenta", Crs))?.Value);
        c.True("交叉并发后 HasSettings 保持 True", finalDesc.Attribute(XName.Get("HasSettings", Crs))?.Value == "True" || finalDesc.Elements(XName.Get("HasSettings", Crs)).FirstOrDefault()?.Value == "True");

        c.True("交叉并发后 Table_* SHA-256 完全不变",
            expectedTableHashes.Count > 0 && expectedTableHashes.SequenceEqual(SnapshotTablePayloads(finalSidecarBytes)));
        c.True("交叉并发后 FilterList 与 Look 完整保留",
            XNode.DeepEquals(expectedFilterList, finalDesc.Element(XName.Get("FilterList", Crs))) &&
            XNode.DeepEquals(expectedLook, finalDesc.Element(XName.Get("Look", Crs))));

        c.True("最终 sidecar 仍通过 -1 ↔ 5 双向原位写预演",
            XmpRatingSpanLocator.TrySetValue(finalSidecarBytes, -1, out var toNeg, out _) && toNeg != null &&
            XmpRatingSpanLocator.TrySetValue(toNeg, 5, out _, out _) &&
            XmpRatingSpanLocator.TrySetValue(finalSidecarBytes, 5, out var toFive, out _) && toFive != null &&
            XmpRatingSpanLocator.TrySetValue(toFive, -1, out _, out _));

        var containerPacket = await new TiffXmpContainerAdapter().ReadCanonicalPacketAsync(rawRef);
        var rawStoreRead = await new ContainerRatingStore(rawRef, new TiffXmpContainerAdapter(), XmpRatingSource.Embedded).ReadAsync();
        c.True("RAW 容器仍可经 TiffXmpContainerAdapter 与 ContainerRatingStore 回读且 Rating=4",
            containerPacket is { Length: > 0 } && rawStoreRead.State == XmpRatingState.Rated && rawStoreRead.Value == 4);

        bool hasTempArtifacts = Directory.EnumerateFiles(crossDir, "*", SearchOption.AllDirectories)
            .Any(p => p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".bak", StringComparison.OrdinalIgnoreCase));
        c.True("交叉并发后无任何 .tmp/.bak 临时或备份文件残留", !hasTempArtifacts);
        c.Equal("交叉并发结束后 DiskWriteTracker 归零", 0, DiskWriteTracker.ActiveCount);
    }

    private static List<string> SnapshotTablePayloads(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet), LoadOptions.PreserveWhitespace);
        var list = new List<string>();
        foreach (var attr in doc.Descendants().SelectMany(e => e.Attributes()).Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal)))
            list.Add($"A|{attr.Name.NamespaceName}|{attr.Name.LocalName}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attr.Value)))}");
        foreach (var el in doc.Descendants().Where(e => e.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal) && !e.HasElements))
            list.Add($"E|{el.Name.NamespaceName}|{el.Name.LocalName}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(el.Value)))}");
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static List<string> SnapshotCrs(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet), LoadOptions.PreserveWhitespace);
        var list = new List<string>();
        int elementIndex = 0;
        foreach (var el in doc.Descendants())
        {
            int index = elementIndex++;
            int attrIndex = 0;
            foreach (var attr in el.Attributes().Where(a => !a.IsNamespaceDeclaration))
            {
                int currentAttr = attrIndex++;
                if (attr.Name.NamespaceName == Crs)
                    list.Add($"{index}:{currentAttr}:A|{attr.Name.LocalName}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attr.Value)))}");
            }

            if (el.Name.NamespaceName == Crs && !el.HasElements)
                list.Add($"{index}:E|{el.Name.LocalName}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(el.Value)))}");
        }

        return list;
    }

    private static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string CopyTo(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
        return destination;
    }

    private static PhotoFormatRule[] RawRules() => [new("arw", "ARW", [".arw"])];

    private static string ResolveRepoFile(string relative)
    {
        string direct = Path.GetFullPath(relative);
        if (File.Exists(direct)) return direct;

        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent!;
            }
        }

        throw new FileNotFoundException("缺少验收夹具", relative);
    }

    private static bool RatingTrailingWhitespaceAtLeastTwo(byte[] packet)
    {
        if (!XmpRatingSpanLocator.TryLocate(packet, out var span, out _)) return false;
        int count = 0;
        for (int i = span.MarkupEnd; i < packet.Length; i++)
        {
            byte b = packet[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') count++;
            else break;
        }

        return count >= 2;
    }

    private static XElement SingleTopDescription(XDocument doc) =>
        doc.Descendants(XName.Get("RDF", Rdf)).Single().Elements(XName.Get("Description", Rdf)).Single();

    private static byte[] BuildMinimalPacket(string ratingAttr, string extraAttrs, string extraChildren = "", bool duplicateInnerRating = false)
    {
        string innerRating = duplicateInnerRating ? "<xmp:Rating>2</xmp:Rating>" : "";
        string xml = $"<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n" +
            $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"{Rdf}\">" +
            $"<rdf:Description rdf:about=\"\" xmlns:xmp=\"{Xmp}\" xmlns:crs=\"{Crs}\" {ratingAttr} {extraAttrs}>{extraChildren}{innerRating}</rdf:Description>" +
            "</rdf:RDF></x:xmpmeta>\n<?xpacket end=\"w\"?>";
        return Encoding.UTF8.GetBytes(xml);
    }

    private static byte[] BuildRichSidecar()
    {
        const string tableId = "0DA5471E2D7C6364EFB8266EED12326C";
        string xml = $"""
            <?xpacket begin="﻿" id="W5M0MpCehiHzreSzNTczkc9d"?>
            <?keepMe data="1"?>
            <x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="Synthetic ACR 19">
             <rdf:RDF xmlns:rdf="{Rdf}">
              <rdf:Description rdf:about=""
                xmlns:xmp="{Xmp}"
                xmlns:crs="{Crs}"
                xmlns:cam="{Crs}"
                xmlns:tiff="http://ns.adobe.com/tiff/1.0/"
                xmlns:dc="http://purl.org/dc/elements/1.1/"
                xmlns:future="https://example.invalid/future/"
               xmp:Rating="3" tiff:Make="SONY" future:Rating="77" future:Exposure2012="9"
               cam:Exposure2012="+0.50"
               crs:Version="18.2.2"
               crs:CompatibleVersion="285212672"
               crs:OriginalInstanceDigest="DC95597C734992902DEBB1D058A45C3C"
               crs:CompressedSettings="{tableId}"
               crs:Table_{tableId}="aB3-xYz!*#@0123456789"
               crs:AlreadyApplied="False"
               crs:CameraProfile="Adobe Standard"
               crs:LensProfileDigest="8F35447C751B7C64A754979F31C8B4F6">
                <crs:HasSettings>True</crs:HasSettings>
                <crs:Contrast2012>+20</crs:Contrast2012>
                <crs:Table_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA>TableElementPayload_ABC123</crs:Table_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA>
                <crs:ToneCurvePV2012>
                 <rdf:Seq><rdf:li>0, 0</rdf:li><rdf:li>255, 255</rdf:li></rdf:Seq>
                </crs:ToneCurvePV2012>
                <crs:FilterList>
                 <rdf:Seq>
                  <rdf:li rdf:parseType="Resource">
                   <crs:FilterID>1</crs:FilterID>
                   <crs:Filters><rdf:Seq><rdf:li>mask</rdf:li></rdf:Seq></crs:Filters>
                  </rdf:li>
                 </rdf:Seq>
                </crs:FilterList>
                <crs:Look>
                 <rdf:Description crs:Name="Adobe Color" crs:Amount="1" crs:UUID="B952C231111CD8E0ECCF14B86BAA7077" crs:Version="18.2.2">
                  <crs:Parameters rdf:parseType="Resource">
                   <crs:Version>18.2.2</crs:Version>
                   <crs:ProcessVersion>15.4</crs:ProcessVersion>
                   <crs:CameraProfile>LookInnerProfile</crs:CameraProfile>
                  </crs:Parameters>
                 </rdf:Description>
                </crs:Look>
                <dc:subject>
                 <rdf:Bag><rdf:li>旅行 &amp; 风景</rdf:li></rdf:Bag>
                </dc:subject>
                <future:Struct rdf:parseType="Resource">
                 <future:Code>A&amp;B</future:Code>
                 <future:List><rdf:Seq><rdf:li>值 1</rdf:li><rdf:li>值 2</rdf:li></rdf:Seq></future:List>
                </future:Struct>
                <!--keep comment-->
              </rdf:Description>
             </rdf:RDF>
            </x:xmpmeta>
            <?xpacket end="w"?>
            """;
        return Encoding.UTF8.GetBytes(xml);
    }

    private sealed class ScriptedFileRef : IFileRef
    {
        private readonly IFileRef _inner;

        public ScriptedFileRef(IFileRef inner) => _inner = inner;

        public Action? OnOpenRead { get; set; }
        public Func<Task<byte[]?>>? CorruptReadOnce { get; set; }
        public Func<Task>? AfterAtomicWrite { get; set; }
        public StorageCapabilities? CapabilitiesOverride { get; set; }
        public bool FakeNonLocal { get; set; }
        public IFolderRef? ParentOverride { get; set; }
        public int AtomicWriteCalls { get; private set; }

        public string Name => _inner.Name;
        public Uri Path => _inner.Path;
        public StorageItemId StorageId => _inner.StorageId;
        public StorageCapabilities Capabilities => CapabilitiesOverride ?? (FakeNonLocal ? new StorageCapabilities { AtomicReplace = StorageCapability.Unsupported } : _inner.Capabilities);
        public StorageProfile Profile => _inner.Profile;

        public string? TryGetLocalPath() => FakeNonLocal ? null : _inner.TryGetLocalPath();

        public async Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            OnOpenRead?.Invoke();
            if (CorruptReadOnce != null && (await CorruptReadOnce()) is { } custom)
                return new MemoryStream(custom, writable: false);
            return await _inner.OpenReadAsync(cancellationToken);
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) =>
            _inner.GetBasicPropertiesAsync(cancellationToken);

        public async Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) =>
            ParentOverride ?? await _inner.GetParentAsync(cancellationToken);

        public async Task AtomicWriteAsync(Func<Stream, CancellationToken, Task> writeAsync, StorageRevision? expectedRevision = null, CancellationToken cancellationToken = default)
        {
            AtomicWriteCalls++;
            await _inner.AtomicWriteAsync(writeAsync, expectedRevision, cancellationToken);
            if (AfterAtomicWrite != null) await AfterAtomicWrite();
        }

        public Task DeleteAsync(CancellationToken cancellationToken = default) => _inner.DeleteAsync(cancellationToken);
    }

    private sealed class ScriptedFolderRef : IFolderRef
    {
        private readonly IFolderRef _inner;

        public ScriptedFolderRef(IFolderRef inner) => _inner = inner;

        public bool FakeNonLocal { get; set; }
        public Func<IFileRef, IFileRef>? WrapFile { get; set; }

        public string Name => _inner.Name;
        public Uri Path => _inner.Path;
        public StorageItemId StorageId => _inner.StorageId;
        public StorageCapabilities Capabilities => _inner.Capabilities;
        public StorageProfile Profile => _inner.Profile;

        public string? TryGetLocalPath() => FakeNonLocal ? null : _inner.TryGetLocalPath();

        public IAsyncEnumerable<IStorageItemRef> GetItemsAsync(CancellationToken cancellationToken = default) =>
            _inner.GetItemsAsync(cancellationToken);

        public async Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
        {
            var file = await _inner.FindFileAsync(name, cancellationToken);
            return file != null && WrapFile != null ? WrapFile(file) : file;
        }

        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default) =>
            _inner.CreateFileAsync(name, cancellationToken);

        public async Task<IFileRef> CreateFileWithContentAsync(string name, Func<Stream, CancellationToken, Task> writeAsync, CancellationToken cancellationToken = default)
        {
            var created = await _inner.CreateFileWithContentAsync(name, writeAsync, cancellationToken);
            return WrapFile != null ? WrapFile(created) : created;
        }
    }
}
