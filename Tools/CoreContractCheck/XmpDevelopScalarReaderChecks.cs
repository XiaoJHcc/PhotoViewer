using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

internal static class XmpDevelopScalarReaderChecks
{
    private const string Crs = XmpDevelopNamespaces.CameraRaw;
    private const string Rdf = XmpDevelopNamespaces.Rdf;
    private const string Xmp = "http://ns.adobe.com/xap/1.0/";
    private const string Future = "https://example.invalid/future/";
    private const string FixtureRelative = "Fixtures/xmp/acr19-develop-sidecar.xmp";

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("EXIF-06 XMP 标量与基线只读读取（M3）");
        string directory = Path.Combine(root, "xmp-develop-scalar-reader");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);

        string fixturePath = ResolveRepoFile(FixtureRelative);
        byte[] fixtureBytes = File.ReadAllBytes(fixturePath);

        try
        {
            TestReadEditsFromFixtureDerivedPacket(c, fixtureBytes);
            TestRustStylePacketAndLookForms(c);
            TestReaderRejections(c);
            TestBaselineRejections(c);
            TestTryReadBaselineFallbacks(c);
            TestScalarMapAndDiff(c);
            await TestUpdateAsyncPreservesUnknownXmlAndRatingAsync(c, directory, fixtureBytes).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        c.Bytes("全程未修改入库 XMP fixture 原件", fixtureBytes, File.ReadAllBytes(fixturePath));
    }

    private static void TestReadEditsFromFixtureDerivedPacket(Checks c, byte[] fixtureBytes)
    {
        byte[] sourcePacket = BuildSourcePacketFromFixture(fixtureBytes, out _);
        var before = (byte[])sourcePacket.Clone();

        var edits = XmpDevelopScalarReader.ReadEdits(sourcePacket);
        c.True("fixture 构造包 ReadEdits 结果非空", edits.Count > 0);
        c.True("ReadEdits 全部限定 crs 命名空间", edits.All(e => e.NamespaceUri == Crs));
        c.True("属性标量 Exposure2012 读取值正确", edits.Any(e => e.LocalName == "Exposure2012" && e.Value == "+1.35"));
        c.True("简单元素标量 Contrast2012 读取值正确", edits.Any(e => e.LocalName == "Contrast2012" && e.Value == "-25"));
        c.True("简单元素标量 Texture 读取值正确", edits.Any(e => e.LocalName == "Texture" && e.Value == "14"));
        c.True("排除 Version/HasSettings/AlreadyApplied/CompressedSettings",
            !edits.Any(e => e.LocalName is "Version" or "HasSettings" or "AlreadyApplied" or "CompressedSettings"));
        c.True("排除 Table_* 属性与元素", !edits.Any(e => e.LocalName.StartsWith("Table_", StringComparison.Ordinal)));
        c.True("排除嵌套结构、Look、曲线与非简单元素",
            !edits.Any(e => e.LocalName is "Look" or "ToneCurvePV2012" or "FilterList" or "PointColors" or "ColorVariance" or "CustomNested" or "NonSimpleScalar"));
        c.True("排除 rdf:about 与非 crs 命名空间标量",
            !edits.Any(e => e.LocalName is "about" or "Rating" or "Make" or "KeepScalar"));

        var targetBaseline = XmpDevelopScalarReader.ReadBaseline(sourcePacket, "Fixture.ARW");
        c.Equal("ReadBaseline CameraProfile 来自 crs:CameraProfile", "Adobe Standard", targetBaseline.CameraProfile);
        c.Equal("ReadBaseline LookName 来自 Look/rdf:Description 的 crs:Name", "Adobe Color", targetBaseline.LookName);
        c.Equal("ReadBaseline Temperature 支持正号整数", 6100, targetBaseline.AsShotTemperature);
        c.Equal("ReadBaseline Tint 支持负号整数", -15, targetBaseline.AsShotTint);

        c.Bytes("ReadEdits/ReadBaseline 只读不修改输入包字节", before, sourcePacket);
    }

    private static void TestRustStylePacketAndLookForms(Checks c)
    {
        byte[] rustPacket = Encoding.UTF8.GetBytes(RustStylePacket());
        var edits = XmpDevelopScalarReader.ReadEdits(rustPacket);
        c.True("Rust 风格包即使 AlreadyApplied=True 也能提取标量编辑",
            edits.Count == 7 &&
            edits.Any(e => e.LocalName == "Exposure2012" && e.Value == "-0.75") &&
            edits.Any(e => e.LocalName == "Texture" && e.Value == "20") &&
            edits.Any(e => e.LocalName == "Vibrance" && e.Value == "+9"));

        var baseline = XmpDevelopScalarReader.ReadBaseline(rustPacket, "RustRaw.ARW");
        c.True("Rust 风格包基线四元组读取正确",
            baseline == new XmpDevelopBaseline("Adobe Standard", "Rust Look", 5200, -3));

        byte[] simpleLookPacket = BuildMinimalPacket(
            "crs:CameraProfile=\"Profile S\" crs:Temperature=\"-6400\" crs:Tint=\"+21\"",
            "<crs:Look rdf:parseType=\"Resource\"><crs:Name>Simple Look</crs:Name></crs:Look>");
        var simpleBaseline = XmpDevelopScalarReader.ReadBaseline(simpleLookPacket, "Simple.ARW");
        c.True("基线支持 Look/crs:Name 简单子元素及负数 Temperature",
            simpleBaseline == new XmpDevelopBaseline("Profile S", "Simple Look", -6400, 21));

        byte[] elementWhiteBalance = BuildMinimalPacket(
            "crs:CameraProfile=\"Profile E\"",
            "<crs:Temperature>6500</crs:Temperature><crs:Tint>-9</crs:Tint><crs:Look><rdf:Description crs:Name=\"E Look\"/></crs:Look>");
        var elementBaseline = XmpDevelopScalarReader.ReadBaseline(elementWhiteBalance, "Elem.ARW");
        c.True("基线 Temperature/Tint 支持简单元素形态",
            elementBaseline == new XmpDevelopBaseline("Profile E", "E Look", 6500, -9));
    }

    private static void TestReaderRejections(Checks c)
    {
        c.ThrowsExact<InvalidDataException>("ReadEdits 空字节包拒绝",
            () => XmpDevelopScalarReader.ReadEdits(Array.Empty<byte>()));
        c.ThrowsExact<XmlException>("ReadEdits 非 XML 包拒绝",
            () => XmpDevelopScalarReader.ReadEdits(Encoding.UTF8.GetBytes("not an xml packet")));
        string dtd = $"<!DOCTYPE x [<!ENTITY a \"b\">]><rdf:RDF xmlns:rdf=\"{Rdf}\" xmlns:crs=\"{Crs}\"><rdf:Description rdf:about=\"\" crs:Exposure2012=\"&a;\"/></rdf:RDF>";
        c.ThrowsExact<XmlException>("ReadEdits 不解析 DTD",
            () => XmpDevelopScalarReader.ReadEdits(Encoding.UTF8.GetBytes(dtd)));
        c.ThrowsExact<XmlException>("ReadBaseline 不解析 DTD",
            () => XmpDevelopScalarReader.ReadBaseline(Encoding.UTF8.GetBytes(dtd), "A.ARW"));

        byte[] onlyExcluded = BuildMinimalPacket(
            "crs:Version=\"18.2.2\" crs:HasSettings=\"True\" crs:AlreadyApplied=\"False\" crs:CompressedSettings=\"0\" crs:Table_ABCD=\"xyz\"",
            "<crs:ToneCurvePV2012><rdf:Seq><rdf:li>0, 0</rdf:li></rdf:Seq></crs:ToneCurvePV2012>");
        c.ThrowsExact<InvalidDataException>("ReadEdits 无可交付标量时拒绝空结果",
            () => XmpDevelopScalarReader.ReadEdits(onlyExcluded));

        string twoDescriptions = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"{Rdf}\"><rdf:Description rdf:about=\"\" xmlns:crs=\"{Crs}\" crs:Exposure2012=\"1\"/><rdf:Description rdf:about=\"\"/></rdf:RDF></x:xmpmeta>";
        c.ThrowsExact<InvalidDataException>("ReadEdits 多顶层 Description 按 FindSingleTargetDescription 拒绝",
            () => XmpDevelopScalarReader.ReadEdits(Encoding.UTF8.GetBytes(twoDescriptions)));
        c.ThrowsExact<InvalidDataException>("ReadBaseline 多顶层 Description 拒绝",
            () => XmpDevelopScalarReader.ReadBaseline(Encoding.UTF8.GetBytes(twoDescriptions), "A.ARW"));

        string twoRdfs = $"<root><rdf:RDF xmlns:rdf=\"{Rdf}\"><rdf:Description rdf:about=\"\" xmlns:crs=\"{Crs}\" crs:Exposure2012=\"1\"/></rdf:RDF><rdf:RDF xmlns:rdf=\"{Rdf}\"><rdf:Description rdf:about=\"\"/></rdf:RDF></root>";
        c.ThrowsExact<InvalidDataException>("ReadEdits 多 rdf:RDF 拒绝",
            () => XmpDevelopScalarReader.ReadEdits(Encoding.UTF8.GetBytes(twoRdfs)));

        byte[] attrAndElement = BuildMinimalPacket("crs:Exposure2012=\"0\"", "<crs:Exposure2012>1</crs:Exposure2012>");
        c.ThrowsExact<InvalidDataException>("同名属性加简单元素重复标量拒绝",
            () => XmpDevelopScalarReader.ReadEdits(attrAndElement));

        byte[] twoElements = BuildMinimalPacket("", "<crs:Exposure2012>1</crs:Exposure2012><crs:Exposure2012>2</crs:Exposure2012>");
        c.ThrowsExact<InvalidDataException>("重复简单元素标量拒绝",
            () => XmpDevelopScalarReader.ReadEdits(twoElements));
    }

    private static void TestBaselineRejections(Checks c)
    {
        byte[] noProfile = BuildMinimalPacket("crs:Temperature=\"5000\" crs:Tint=\"0\"", "<crs:Look><rdf:Description crs:Name=\"L\"/></crs:Look>");
        c.ThrowsExact<InvalidDataException>("ReadBaseline 缺 CameraProfile 拒绝",
            () => XmpDevelopScalarReader.ReadBaseline(noProfile, "A.ARW"));

        byte[] noLook = BuildMinimalPacket("crs:CameraProfile=\"P\" crs:Temperature=\"5000\" crs:Tint=\"0\"", "");
        c.ThrowsExact<InvalidDataException>("ReadBaseline 缺 Look 拒绝",
            () => XmpDevelopScalarReader.ReadBaseline(noLook, "A.ARW"));

        byte[] twoLooks = BuildMinimalPacket(
            "crs:CameraProfile=\"P\" crs:Temperature=\"5000\" crs:Tint=\"0\"",
            "<crs:Look><crs:Name>A</crs:Name></crs:Look><crs:Look><crs:Name>B</crs:Name></crs:Look>");
        c.ThrowsExact<InvalidDataException>("ReadBaseline 多 Look 拒绝",
            () => XmpDevelopScalarReader.ReadBaseline(twoLooks, "A.ARW"));

        byte[] namelessLook = BuildMinimalPacket("crs:CameraProfile=\"P\" crs:Temperature=\"5000\" crs:Tint=\"0\"", "<crs:Look><crs:Amount>1</crs:Amount></crs:Look>");
        c.ThrowsExact<InvalidDataException>("ReadBaseline Look 缺 Name 拒绝",
            () => XmpDevelopScalarReader.ReadBaseline(namelessLook, "A.ARW"));

        byte[] missingTemperature = BuildMinimalPacket("crs:CameraProfile=\"P\" crs:Tint=\"0\"", "<crs:Look><crs:Name>L</crs:Name></crs:Look>");
        c.ThrowsExact<InvalidDataException>("ReadBaseline 缺 Temperature 拒绝",
            () => XmpDevelopScalarReader.ReadBaseline(missingTemperature, "A.ARW"));

        byte[] missingTint = BuildMinimalPacket("crs:CameraProfile=\"P\" crs:Temperature=\"5000\"", "<crs:Look><crs:Name>L</crs:Name></crs:Look>");
        c.ThrowsExact<InvalidDataException>("ReadBaseline 缺 Tint 拒绝",
            () => XmpDevelopScalarReader.ReadBaseline(missingTint, "A.ARW"));

        foreach (string invalid in new[] { "abc", "12.5", "", "1,000", "99999999999999999999" })
        {
            byte[] badTemp = BuildMinimalPacket($"crs:CameraProfile=\"P\" crs:Temperature=\"{invalid}\" crs:Tint=\"0\"",
                "<crs:Look><crs:Name>L</crs:Name></crs:Look>");
            c.ThrowsExact<InvalidDataException>($"ReadBaseline 非法 Temperature \"{invalid}\" 拒绝",
                () => XmpDevelopScalarReader.ReadBaseline(badTemp, "A.ARW"));
        }
    }

    private static void TestTryReadBaselineFallbacks(Checks c)
    {
        byte[] nonEnhanced = BuildMinimalPacket(
            "crs:CameraProfile=\"Camera Embedded\" crs:WhiteBalance=\"As Shot\" crs:Temperature=\"5300\" crs:Tint=\"+6\"",
            "<crs:Exposure2012>0</crs:Exposure2012>");
        c.True("非增强 profile 无 Look 时 TryReadBaseline 返回 false",
            !XmpDevelopScalarReader.TryReadBaseline(nonEnhanced, "E.ARW", out var nonEnhancedBaseline) && nonEnhancedBaseline == null);
        c.ThrowsExact<InvalidDataException>("非增强 profile 严格 ReadBaseline 仍拒绝",
            () => XmpDevelopScalarReader.ReadBaseline(nonEnhanced, "E.ARW"));

        byte[] incrementalWb = BuildMinimalPacket(
            "crs:CameraProfile=\"Embedded\" crs:WhiteBalance=\"Custom\" crs:IncrementalTemperature=\"+25\" crs:IncrementalTint=\"-10\" crs:Exposure2012=\"0\"",
            "<crs:Look><crs:Name>Base Look</crs:Name></crs:Look>");
        c.True("仅 IncrementalTemperature/Tint 无绝对温时 TryReadBaseline 返回 false",
            !XmpDevelopScalarReader.TryReadBaseline(incrementalWb, "I.ARW", out var incrementalBaseline) && incrementalBaseline == null);
        c.ThrowsExact<InvalidDataException>("仅增量白平衡严格 ReadBaseline 仍拒绝",
            () => XmpDevelopScalarReader.ReadBaseline(incrementalWb, "I.ARW"));
        var incrementalEdits = XmpDevelopScalarReader.ReadEdits(incrementalWb);
        c.True("ReadEdits 保留 IncrementalTemperature/Tint 原始字符串标量",
            incrementalEdits.Any(e => e.LocalName == "IncrementalTemperature" && e.Value == "+25") &&
            incrementalEdits.Any(e => e.LocalName == "IncrementalTint" && e.Value == "-10") &&
            XmpDevelopScalarReader.ScalarMap(incrementalEdits)["IncrementalTemperature"] == "+25");

        byte[] missingProfile = BuildMinimalPacket("crs:Temperature=\"5000\" crs:Tint=\"0\"", "<crs:Look><crs:Name>L</crs:Name></crs:Look>");
        c.True("缺 CameraProfile 时 TryReadBaseline 返回 false",
            !XmpDevelopScalarReader.TryReadBaseline(missingProfile, "M.ARW", out _));

        byte[] namelessLook = BuildMinimalPacket("crs:CameraProfile=\"P\" crs:Temperature=\"5000\" crs:Tint=\"0\"", "<crs:Look><crs:Amount>1</crs:Amount></crs:Look>");
        c.True("Look 缺 Name 时 TryReadBaseline 返回 false（不回退伪造）",
            !XmpDevelopScalarReader.TryReadBaseline(namelessLook, "L.ARW", out _));

        byte[] invalidTemperature = BuildMinimalPacket("crs:CameraProfile=\"P\" crs:Temperature=\"NaN\" crs:Tint=\"0\"", "<crs:Look><crs:Name>L</crs:Name></crs:Look>");
        c.True("非法 Temperature 时 TryReadBaseline 返回 false",
            !XmpDevelopScalarReader.TryReadBaseline(invalidTemperature, "T.ARW", out _));

        byte[] valid = Encoding.UTF8.GetBytes(RustStylePacket());
        c.True("完整基线 TryReadBaseline 返回 true 且与严格读取一致",
            XmpDevelopScalarReader.TryReadBaseline(valid, "RustRaw.ARW", out var tried) &&
            tried == XmpDevelopScalarReader.ReadBaseline(valid, "RustRaw.ARW"));

        c.ThrowsExact<InvalidDataException>("TryReadBaseline 损坏 XML 抛 InvalidDataException",
            () => XmpDevelopScalarReader.TryReadBaseline(Encoding.UTF8.GetBytes("not xml at all"), "A.ARW", out _));
        string dtd = $"<!DOCTYPE x [<!ENTITY a \"b\">]><rdf:RDF xmlns:rdf=\"{Rdf}\" xmlns:crs=\"{Crs}\"><rdf:Description rdf:about=\"\" crs:CameraProfile=\"&a;\"/></rdf:RDF>";
        c.ThrowsExact<InvalidDataException>("TryReadBaseline DTD 包抛 InvalidDataException",
            () => XmpDevelopScalarReader.TryReadBaseline(Encoding.UTF8.GetBytes(dtd), "A.ARW", out _));
        c.ThrowsExact<InvalidDataException>("TryReadBaseline 空包抛 InvalidDataException",
            () => XmpDevelopScalarReader.TryReadBaseline(Array.Empty<byte>(), "A.ARW", out _));
        string twoDesc = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"{Rdf}\"><rdf:Description rdf:about=\"\"/><rdf:Description rdf:about=\"\"/></rdf:RDF></x:xmpmeta>";
        c.ThrowsExact<InvalidDataException>("TryReadBaseline 顶层结构歧义抛 InvalidDataException",
            () => XmpDevelopScalarReader.TryReadBaseline(Encoding.UTF8.GetBytes(twoDesc), "A.ARW", out _));
    }

    private static void TestScalarMapAndDiff(Checks c)
    {
        byte[] rustPacket = Encoding.UTF8.GetBytes(RustStylePacket());
        var snapshot = XmpDevelopScalarReader.ReadEdits(rustPacket);
        var map = XmpDevelopScalarReader.ScalarMap(snapshot);
        c.Equal("ScalarMap 保留原始 Temperature 字符串", "+5200", map["Temperature"]);
        c.Equal("ScalarMap 保留原始 Tint 负号字符串", "-3", map["Tint"]);

        string currentXml = RustStylePacket()
            .Replace("crs:Exposure2012=\"-0.75\"", "crs:Exposure2012=\"+1.00\"", StringComparison.Ordinal)
            .Replace("</rdf:Description>", "  <crs:Dehaze>12</crs:Dehaze>\n  </rdf:Description>", StringComparison.Ordinal);
        var current = XmpDevelopScalarReader.ReadEdits(Encoding.UTF8.GetBytes(currentXml));
        var diff = XmpDevelopScalarReader.DiffScalarEdits(snapshot, current);
        c.True("DiffScalarEdits 只返回变更与新增标量且保持原始值",
            diff.Count == 2 &&
            diff[0].LocalName == "Exposure2012" && diff[0].Value == "+1.00" &&
            diff[1].LocalName == "Dehaze" && diff[1].Value == "12");

        byte[] sameNumericDifferentText = BuildMinimalPacket("crs:SharpenRadius=\"1.0\"", "");
        byte[] originalText = BuildMinimalPacket("crs:SharpenRadius=\"+1.0\"", "");
        var rawDiff = XmpDevelopScalarReader.DiffScalarEdits(
            XmpDevelopScalarReader.ReadEdits(originalText),
            XmpDevelopScalarReader.ReadEdits(sameNumericDifferentText));
        c.True("DiffScalarEdits 不做数值归一化、按原始字符串比较",
            rawDiff.Count == 1 && rawDiff[0].Value == "1.0");

        c.ThrowsExact<ArgumentException>("ScalarMap 拒绝重复本地名",
            () => XmpDevelopScalarReader.ScalarMap(new[]
            {
                XmpDevelopScalarEdit.Crs("Exposure2012", "1"),
                XmpDevelopScalarEdit.Crs("Exposure2012", "2"),
            }));
        c.ThrowsExact<ArgumentException>("ScalarMap 拒绝非 crs 命名空间项",
            () => XmpDevelopScalarReader.ScalarMap(new[] { new XmpDevelopScalarEdit(Xmp, "Rating", "3") }));
    }

    private static async Task TestUpdateAsyncPreservesUnknownXmlAndRatingAsync(Checks c, string root, byte[] fixtureBytes)
    {
        XNamespace future = Future;
        var targetDoc = XDocument.Parse(Encoding.UTF8.GetString(fixtureBytes), LoadOptions.PreserveWhitespace);
        var targetDesc = SingleTopDescription(targetDoc);
        targetDesc.Add(new XElement(future + "KeepMe",
            new XAttribute(XName.Get("parseType", Rdf), "Resource"),
            new XElement(future + "Item", "keep & 保留")));
        targetDesc.Add(new XElement(XName.Get("FutureUnknownStruct", Crs),
            new XElement(XName.Get("Seq", Rdf), new XElement(XName.Get("li", Rdf), "keep-curve-like"))));
        byte[] targetOriginal = SerializeWithXpacket(targetDoc);

        string sidecarPath = Path.Combine(root, "RustMerge.xmp");
        File.WriteAllBytes(sidecarPath, targetOriginal);

        byte[] sourcePacket = BuildSourcePacketFromFixture(fixtureBytes, out _, lookName: "Source Other Look");
        var sourceEdits = XmpDevelopScalarReader.ReadEdits(sourcePacket);
        var sourceBaseline = XmpDevelopScalarReader.ReadBaseline(sourcePacket, "Shot.ARW");
        c.Equal("源包 Look 基线可读出但不动目标 Look 标量提取", "Source Other Look", sourceBaseline.LookName);

        var beforeDesc = SingleTopDescription(XDocument.Parse(Encoding.UTF8.GetString(targetOriginal), LoadOptions.PreserveWhitespace));
        var beforeKeepMe = beforeDesc.Element(future + "KeepMe");
        var beforeFutureStruct = beforeDesc.Element(XName.Get("FutureUnknownStruct", Crs));
        var beforeLook = beforeDesc.Element(XName.Get("Look", Crs));
        var beforeFilter = beforeDesc.Element(XName.Get("FilterList", Crs));
        var beforeTables = SnapshotTableDigests(targetOriginal);

        var writer = new XmpDevelopSidecarWriter();
        var result = await writer.UpdateAsync(new LocalFileRef(sidecarPath), sourceEdits).ConfigureAwait(false);

        c.True("ReadEdits 输出直接交给 UpdateAsync 成功", !result.Created && result.Packet.Length > 0);
        c.True("UpdateAsync 写后共享自检通过", XmpDevelopEditor.VerifyEditedPacket(targetOriginal, result.Packet, sourceEdits).Succeeded);
        c.Bytes("UpdateAsync 落盘字节与回读一致", result.Packet, File.ReadAllBytes(sidecarPath));

        var afterDoc = XDocument.Parse(Encoding.UTF8.GetString(result.Packet), LoadOptions.PreserveWhitespace);
        var afterDesc = SingleTopDescription(afterDoc);
        c.Equal("UpdateAsync 更新目标 Exposure2012 属性", "+1.35", afterDesc.Attribute(XName.Get("Exposure2012", Crs))?.Value);
        c.Equal("UpdateAsync 保持目标 Contrast2012 属性形态并更新值", "-25", afterDesc.Attribute(XName.Get("Contrast2012", Crs))?.Value);
        c.Equal("UpdateAsync 保持目标 Texture 属性形态并更新值", "14", afterDesc.Attribute(XName.Get("Texture", Crs))?.Value);

        c.True("未知命名空间 XML 子树完整保留", XNode.DeepEquals(beforeKeepMe, afterDesc.Element(future + "KeepMe")));
        c.True("未知 crs 嵌套结构完整保留且未转标量", XNode.DeepEquals(beforeFutureStruct, afterDesc.Element(XName.Get("FutureUnknownStruct", Crs))));
        c.True("目标 Look 子树完整保留（源 Look 未作为标量覆盖）", XNode.DeepEquals(beforeLook, afterDesc.Element(XName.Get("Look", Crs))));
        c.True("目标 FilterList 子树完整保留", XNode.DeepEquals(beforeFilter, afterDesc.Element(XName.Get("FilterList", Crs))));
        c.True("Table_* 负载 SHA-256 全部不变", beforeTables.SequenceEqual(SnapshotTableDigests(result.Packet)));

        var rating = XmpRatingReader.ReadPacket(result.Packet, XmpRatingSource.Sidecar);
        c.True("目标 Rating=3 保持不变且仍可双向原位写",
            rating.State == XmpRatingState.Rated && rating.Value == 3 &&
            XmpRatingSpanLocator.TrySetValue(result.Packet, -1, out _, out _) &&
            XmpRatingSpanLocator.TrySetValue(result.Packet, 5, out _, out _));
        c.Equal("目标 HasSettings 保持 True", "True", afterDesc.Attribute(XName.Get("HasSettings", Crs))?.Value ?? afterDesc.Elements(XName.Get("HasSettings", Crs)).FirstOrDefault()?.Value);
        c.True("无 .tmp/.bak 残留", !Directory.EnumerateFiles(root).Any(p => p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)));
    }

    private static byte[] BuildSourcePacketFromFixture(byte[] fixtureBytes, out XDocument doc, string lookName = "Adobe Color")
    {
        doc = XDocument.Parse(Encoding.UTF8.GetString(fixtureBytes), LoadOptions.PreserveWhitespace);
        var target = SingleTopDescription(doc);

        target.SetAttributeValue(XName.Get("Exposure2012", Crs), "+1.35");
        target.Attribute(XName.Get("Contrast2012", Crs))?.Remove();
        target.Add(new XElement(XName.Get("Contrast2012", Crs), "-25"));
        target.Attribute(XName.Get("Texture", Crs))?.Remove();
        target.Add(new XElement(XName.Get("Texture", Crs), "14"));

        target.SetAttributeValue(XName.Get("Temperature", Crs), "+6100");
        target.SetAttributeValue(XName.Get("Tint", Crs), "-15");
        target.SetAttributeValue(XName.Get("Version", Crs), "19.0");
        target.SetAttributeValue(XName.Get("AlreadyApplied", Crs), "True");
        target.SetAttributeValue(XName.Get("CompressedSettings", Crs), "0DA5471E2D7C6364EFB8266EED12326C");
        target.Add(new XElement(XName.Get("CustomNested", Crs), new XElement(XName.Get("Inner", Crs), "5")));
        target.Add(new XElement(XName.Get("NonSimpleScalar", Crs), new XElement(XName.Get("Leaf", Crs), "7")));

        XNamespace future = Future;
        target.SetAttributeValue(future + "KeepScalar", "future-value");
        target.Add(new XElement(future + "NestedScalar", "99"));

        var lookNameAttr = target.Element(XName.Get("Look", Crs))?.Element(XName.Get("Description", Rdf))?.Attribute(XName.Get("Name", Crs));
        if (lookNameAttr != null) lookNameAttr.Value = lookName;

        return SerializeWithXpacket(doc);
    }

    private static string RustStylePacket() =>
        $"<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n" +
        $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"{Rdf}\">" +
        $"<rdf:Description rdf:about=\"\"\n  xmlns:crs=\"{Crs}\" xmlns:xmp=\"{Xmp}\" xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\"\n" +
        "  crs:Version=\"18.2.2\" crs:HasSettings=\"True\" crs:AlreadyApplied=\"True\" crs:CompressedSettings=\"ABCDEF\"\n" +
        "  crs:Table_0DA5471E2D7C6364EFB8266EED12326C=\"TablePayload\"\n" +
        "  crs:RawFileName=\"RustRaw.ARW\" crs:CameraProfile=\"Adobe Standard\" crs:Temperature=\"+5200\" crs:Tint=\"-3\"\n" +
        "  crs:Exposure2012=\"-0.75\" xmp:Rating=\"4\" tiff:Make=\"SONY\">\n" +
        "    <crs:Texture>20</crs:Texture>\n" +
        "    <crs:Vibrance>+9</crs:Vibrance>\n" +
        "    <crs:ToneCurvePV2012><rdf:Seq><rdf:li>0, 0</rdf:li><rdf:li>255, 255</rdf:li></rdf:Seq></crs:ToneCurvePV2012>\n" +
        "    <crs:Look><rdf:Description crs:Name=\"Rust Look\" crs:Amount=\"1\" crs:UUID=\"B952C231111CD8E0ECCF14B86BAA7077\"/></crs:Look>\n" +
        "  </rdf:Description>\n</rdf:RDF></x:xmpmeta>\n<?xpacket end=\"w\"?>";

    private static byte[] BuildMinimalPacket(string extraAttrs, string extraChildren) =>
        Encoding.UTF8.GetBytes(
            $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"{Rdf}\">" +
            $"<rdf:Description rdf:about=\"\" xmlns:crs=\"{Crs}\" {extraAttrs}>{extraChildren}</rdf:Description>" +
            "</rdf:RDF></x:xmpmeta>");

    private static byte[] SerializeWithXpacket(XDocument doc)
    {
        var withPacket = new XDocument(doc.Nodes());
        withPacket.AddFirst(new XProcessingInstruction("xpacket", "begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\""));
        withPacket.Add(new XText("\n"), new XProcessingInstruction("xpacket", "end=\"w\""));

        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            OmitXmlDeclaration = true,
            Indent = false,
            NewLineHandling = NewLineHandling.None,
        };
        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, settings)) withPacket.Save(writer);
        return ms.ToArray();
    }

    private static List<string> SnapshotTableDigests(byte[] packet)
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

    private static XElement SingleTopDescription(XDocument doc) =>
        doc.Descendants(XName.Get("RDF", Rdf)).Single().Elements(XName.Get("Description", Rdf)).Single();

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
}
