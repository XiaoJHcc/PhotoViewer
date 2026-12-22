using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace RawDevelopNativeCheck;

/// <summary>
/// End-to-end XMP interchange contract: native sidecar restore, recipe edit, native packet export,
/// Core scalar reader, and transactional Core sidecar merge on working copies only.
/// </summary>
internal static class XmpClosedLoopCheck
{
    private const string Crs = XmpDevelopNamespaces.CameraRaw;
    private const string Rdf = XmpDevelopNamespaces.Rdf;
    private const string XmpMeta = XmpDevelopNamespaces.XmpMeta;
    private const string Xmp = "http://ns.adobe.com/xap/1.0/";

    public static async Task<CheckAccumulator> RunAsync(string sourceArwPath, string outputRoot)
    {
        var r = new CheckAccumulator("8_xmp_sidecar_closed_loop");
        var metrics = new Dictionary<string, object?>();
        r.Metrics["closedLoop"] = metrics;

        string? rawFixturePath = null;
        string? xmpFixturePath = null;
        string? rawFixtureShaBefore = null;
        string? xmpFixtureShaBefore = null;
        var sourceArwShaBefore = File.Exists(sourceArwPath) ? Sha256Hex(sourceArwPath) : null;
        var session = NativeSession.Open(null, PvAbi.GpuDefault);
        try
        {
            rawFixturePath = ResolveRepoFile("Fixtures/raw/A7C01489.ARW");
            xmpFixturePath = ResolveRepoFile("Fixtures/xmp/acr19-develop-sidecar.xmp");
            rawFixtureShaBefore = Sha256Hex(rawFixturePath);
            xmpFixtureShaBefore = Sha256Hex(xmpFixturePath);

            var roundtripDir = Path.Combine(outputRoot, "xmp-sidecar");
            Directory.CreateDirectory(roundtripDir);
            var workRawPath = Path.Combine(roundtripDir, "A7C01489.ARW");
            var workXmpPath = Path.Combine(roundtripDir, "A7C01489.xmp");

            if (SamePath(workRawPath, rawFixturePath) || SamePath(workRawPath, sourceArwPath) ||
                SamePath(workXmpPath, xmpFixturePath) || SamePath(workRawPath, workXmpPath))
            {
                throw new InvalidOperationException("Working copy paths must be distinct from fixtures, source ARW and each other.");
            }

            File.Copy(rawFixturePath, workRawPath, overwrite: true);
            File.Copy(xmpFixturePath, workXmpPath, overwrite: true);

            var workRawShaBefore = Sha256Hex(workRawPath);
            var sidecarRef = new LocalFileRef(workXmpPath);
            metrics["workingRawPath"] = workRawPath;
            metrics["workingSidecarPath"] = workXmpPath;

            var sidecarBeforeBytes = await ReadAllBytesAsync(sidecarRef).ConfigureAwait(false);
            var beforeSidecarExposure = ParseDouble(ReadCrsScalar(sidecarBeforeBytes, "Exposure2012"));
            var beforeTables = SnapshotTablePayloads(sidecarBeforeBytes);
            var beforeUnknowns = SnapshotNonCrsPreservables(sidecarBeforeBytes);
            var beforeRating = XmpRatingReader.ReadPacket(sidecarBeforeBytes, XmpRatingSource.Sidecar);
            var beforeFilter = SingleTopDescription(XDocument.Parse(Encoding.UTF8.GetString(sidecarBeforeBytes)))
                .Elements(XName.Get("FilterList", Crs)).SingleOrDefault();

            r.Assert(beforeTables.Count > 0, "Fixture sidecar must contain Table_* entries.");
            r.Assert(beforeUnknowns.Count > 0, "Fixture sidecar must contain non-crs/non-xmp fields to preserve.");
            r.Assert(beforeFilter is not null, "Fixture sidecar must contain crs:FilterList.");

            session.OpenPhoto(workRawPath, decodeFull: false, createRenderer: false);
            var sidecarXml = Encoding.UTF8.GetString(await ReadAllBytesAsync(sidecarRef).ConfigureAwait(false));
            var applyInfoJson = session.ApplyXmp(workXmpPath, sidecarXml, lenient: 1);

            using var infoDoc = JsonDocument.Parse(applyInfoJson);
            var warnings = new List<string>();
            if (infoDoc.RootElement.TryGetProperty("warnings", out var warningsEl) &&
                warningsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in warningsEl.EnumerateArray())
                {
                    if (w.ValueKind == JsonValueKind.String) warnings.Add(w.GetString() ?? "");
                }
            }
            var skippedCount = infoDoc.RootElement.TryGetProperty("skipped", out var skippedEl) &&
                               skippedEl.ValueKind == JsonValueKind.Array
                ? skippedEl.GetArrayLength()
                : 0;
            var substitute = infoDoc.RootElement.TryGetProperty("substitute", out var subEl) &&
                             subEl.ValueKind == JsonValueKind.String
                ? subEl.GetString()
                : null;

            NativeMethods.EnsureOk(
                NativeMethods.pv_photo_get_parameter(session.Photo, "exposure", out var exposureAfterApply),
                "pv_photo_get_parameter(exposure after apply)");
            metrics["applyInfoJson"] = applyInfoJson;
            metrics["warningsJson"] = JsonSerializer.Serialize(warnings);
            metrics["warnings"] = warnings;
            metrics["warningCount"] = warnings.Count;
            metrics["skippedCount"] = skippedCount;
            metrics["substitute"] = substitute;
            metrics["exposureAfterApplyNative"] = exposureAfterApply;
            metrics["exposureBeforeSidecar"] = beforeSidecarExposure;
            r.Assert(Math.Abs(exposureAfterApply - beforeSidecarExposure) < 0.01,
                     $"Native exposure after applying sidecar ({exposureAfterApply}) differs from sidecar Exposure2012 ({beforeSidecarExposure}).");

            var packetBeforeBytes = session.GetXmpPacketBytes();
            var packetExposureBefore = ReadPacketExposure(packetBeforeBytes);
            metrics["packetExposureBefore"] = packetExposureBefore;
            r.Assert(Math.Abs(packetExposureBefore - exposureAfterApply) < 0.01,
                     $"Native packet before edit Exposure2012 ({packetExposureBefore}) does not match session exposure ({exposureAfterApply}).");

            var expectedNativeAfter = exposureAfterApply + 0.25f;
            NativeMethods.EnsureOk(
                NativeMethods.pv_photo_set_parameter(session.Photo, "exposure", expectedNativeAfter),
                "pv_photo_set_parameter(exposure, current + 0.25)");
            NativeMethods.EnsureOk(
                NativeMethods.pv_photo_get_parameter(session.Photo, "exposure", out var exposureAfterEdit),
                "pv_photo_get_parameter(exposure after +0.25)");
            metrics["exposureAfterEditNative"] = exposureAfterEdit;
            r.Assert(Math.Abs(exposureAfterEdit - expectedNativeAfter) < 1e-4f,
                     $"Native exposure after +0.25 is {exposureAfterEdit}, expected {expectedNativeAfter}.");

            var packetAfterBytes = session.GetXmpPacketBytes();
            var edits = XmpDevelopScalarReader.ReadEdits(packetAfterBytes);
            var packetExposureAfter = ReadPacketExposure(packetAfterBytes);
            metrics["packetExposureAfter"] = packetExposureAfter;
            metrics["readEditsCount"] = edits.Count;
            r.Assert(Math.Abs((packetExposureAfter - packetExposureBefore) - 0.25) < 0.005,
                     $"Packet Exposure2012 delta is {packetExposureAfter - packetExposureBefore}, expected 0.25.");

            var baseline = XmpDevelopScalarReader.ReadBaseline(packetAfterBytes, Path.GetFileName(workRawPath));
            metrics["baseline"] = new Dictionary<string, object?>
            {
                ["cameraProfile"] = baseline.CameraProfile,
                ["lookName"] = baseline.LookName,
                ["asShotTemperature"] = baseline.AsShotTemperature,
                ["asShotTint"] = baseline.AsShotTint,
            };
            r.Assert(!string.IsNullOrWhiteSpace(baseline.CameraProfile) && !string.IsNullOrWhiteSpace(baseline.LookName),
                     "ReadBaseline returned empty CameraProfile or LookName.");

            var writer = new XmpDevelopSidecarWriter();
            var updated = await writer.UpdateAsync(sidecarRef, edits).ConfigureAwait(false);
            r.Assert(!updated.Created, "UpdateAsync must report Created=false for an existing sidecar.");

            var sidecarAfterBytes = await ReadAllBytesAsync(sidecarRef).ConfigureAwait(false);
            r.Assert(sidecarAfterBytes.AsSpan().SequenceEqual(updated.Packet),
                     "Readback sidecar bytes differ from UpdateAsync result packet.");

            var afterSidecarExposure = ParseDouble(ReadCrsScalar(sidecarAfterBytes, "Exposure2012"));
            var afterTables = SnapshotTablePayloads(sidecarAfterBytes);
            var afterUnknowns = SnapshotNonCrsPreservables(sidecarAfterBytes);
            var afterRating = XmpRatingReader.ReadPacket(sidecarAfterBytes, XmpRatingSource.Sidecar);
            var afterFilter = SingleTopDescription(XDocument.Parse(Encoding.UTF8.GetString(sidecarAfterBytes)))
                .Elements(XName.Get("FilterList", Crs)).SingleOrDefault();

            var workRawShaAfter = Sha256Hex(workRawPath);
            var rawFixtureShaAfter = Sha256Hex(rawFixturePath);
            var xmpFixtureShaAfter = Sha256Hex(xmpFixturePath);

            metrics["sidecarExposureBefore"] = beforeSidecarExposure;
            metrics["sidecarExposureAfter"] = afterSidecarExposure;
            metrics["sidecarExposureDelta"] = afterSidecarExposure - beforeSidecarExposure;
            metrics["tableCountBefore"] = beforeTables.Count;
            metrics["tableCountAfter"] = afterTables.Count;
            metrics["tablesPreserved"] = beforeTables.SequenceEqual(afterTables);
            metrics["filterListPreserved"] = beforeFilter is not null && afterFilter is not null &&
                                             XNode.DeepEquals(beforeFilter, afterFilter);
            metrics["unknownFieldsCount"] = beforeUnknowns.Count;
            metrics["unknownFieldsPreserved"] = beforeUnknowns.SequenceEqual(afterUnknowns);
            metrics["ratingBefore"] = new { State = beforeRating.State.ToString(), Value = beforeRating.Value };
            metrics["ratingAfter"] = new { State = afterRating.State.ToString(), Value = afterRating.Value };
            metrics["workingRawSha256Before"] = workRawShaBefore;
            metrics["workingRawSha256After"] = workRawShaAfter;
            metrics["sourceArwSha256Unchanged"] = sourceArwShaBefore is not null &&
                                                  File.Exists(sourceArwPath) &&
                                                  Sha256Hex(sourceArwPath) == sourceArwShaBefore;
            r.Assert(metrics["sourceArwSha256Unchanged"] is true, "Source ARW SHA-256 changed.");

            r.Assert(Math.Abs(afterSidecarExposure - (beforeSidecarExposure + 0.25)) < 0.01,
                     $"Sidecar Exposure2012 after write is {afterSidecarExposure}, expected ~{beforeSidecarExposure + 0.25} (increase of 0.25).");
            r.Assert(beforeTables.Count > 0 && beforeTables.SequenceEqual(afterTables),
                     "Table_* values changed during sidecar UpdateAsync.");
            r.Assert(beforeFilter is not null && afterFilter is not null && XNode.DeepEquals(beforeFilter, afterFilter),
                     "crs:FilterList subtree changed during sidecar UpdateAsync.");
            r.Assert(beforeUnknowns.Count > 0 && beforeUnknowns.SequenceEqual(afterUnknowns),
                     "Non-crs/non-xmp (unknown or camera/exif namespace) fields changed during sidecar UpdateAsync.");
            r.Assert(beforeRating.State == afterRating.State && beforeRating.Value == afterRating.Value,
                     $"Rating changed during UpdateAsync: before {beforeRating.State}/{beforeRating.Value}, after {afterRating.State}/{afterRating.Value}.");
            r.Assert(workRawShaBefore == workRawShaAfter, "Working RAW copy SHA-256 changed.");
        }
        catch (Exception ex)
        {
            r.Fail($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            CollectTeardown(session, r);

            if (rawFixturePath is not null && File.Exists(rawFixturePath) && rawFixtureShaBefore is not null)
            {
                var unchanged = Sha256Hex(rawFixturePath) == rawFixtureShaBefore;
                metrics["rawFixtureSha256Unchanged"] = unchanged;
                r.Assert(unchanged, "RAW fixture SHA-256 changed.");
            }
            if (xmpFixturePath is not null && File.Exists(xmpFixturePath) && xmpFixtureShaBefore is not null)
            {
                var unchanged = Sha256Hex(xmpFixturePath) == xmpFixtureShaBefore;
                metrics["xmpFixtureSha256Unchanged"] = unchanged;
                r.Assert(unchanged, "XMP fixture SHA-256 changed.");
            }
        }

        return r;
    }

    private static double ReadPacketExposure(byte[] packet)
    {
        var edits = XmpDevelopScalarReader.ReadEdits(packet);
        var exposure = edits.FirstOrDefault(e =>
            e.NamespaceUri == XmpDevelopNamespaces.CameraRaw &&
            e.LocalName == "Exposure2012");
        if (exposure is null)
        {
            throw new InvalidDataException("Native XMP packet edits do not contain crs:Exposure2012.");
        }
        return ParseDouble(exposure.Value);
    }

    private static async Task<byte[]> ReadAllBytesAsync(IFileRef file)
    {
        using var stream = await file.OpenReadAsync().ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static string ReadCrsScalar(byte[] packet, string localName)
    {
        var desc = SingleTopDescription(XDocument.Parse(Encoding.UTF8.GetString(packet)));
        var attr = desc.Attribute(XName.Get(localName, Crs));
        if (attr is not null) return attr.Value;
        var element = desc.Elements(XName.Get(localName, Crs)).SingleOrDefault();
        if (element is not null) return element.Value;
        throw new InvalidDataException($"Missing crs:{localName} in packet.");
    }

    private static List<string> SnapshotTablePayloads(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet), LoadOptions.PreserveWhitespace);
        var list = new List<string>();
        foreach (var attr in doc.Descendants().SelectMany(e => e.Attributes())
                     .Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal)))
        {
            list.Add($"A|{attr.Name.NamespaceName}|{attr.Name.LocalName}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attr.Value)))}");
        }
        foreach (var el in doc.Descendants()
                     .Where(e => e.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal) && !e.HasElements))
        {
            list.Add($"E|{el.Name.NamespaceName}|{el.Name.LocalName}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(el.Value)))}");
        }
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static List<string> SnapshotNonCrsPreservables(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet), LoadOptions.PreserveWhitespace);
        var list = new List<string>();
        foreach (var attr in doc.Descendants().SelectMany(e => e.Attributes())
                     .Where(a => !a.IsNamespaceDeclaration && a.Name.NamespaceName != Crs && a.Name.NamespaceName != Xmp))
        {
            list.Add($"A|{attr.Name.NamespaceName}|{attr.Name.LocalName}|{attr.Value}");
        }
        foreach (var el in doc.Descendants()
                     .Where(e => !e.HasElements && e.Name.NamespaceName != Crs &&
                                 e.Name.NamespaceName != Rdf && e.Name.NamespaceName != XmpMeta))
        {
            list.Add($"E|{el.Name.NamespaceName}|{el.Name.LocalName}|{el.Value}");
        }
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static XElement SingleTopDescription(XDocument doc) =>
        doc.Descendants(XName.Get("RDF", Rdf)).Single().Elements(XName.Get("Description", Rdf)).Single();

    private static double ParseDouble(string text) =>
        double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    private static string ResolveRepoFile(string relative)
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
        }
        throw new FileNotFoundException("Fixture file could not be located from working directory or app base.", relative);
    }

    private static void CollectTeardown(NativeSession session, CheckAccumulator r)
    {
        var report = session.Teardown();
        if (report.Issues.Count > 0)
        {
            r.Fail($"Native session teardown issues: {string.Join("; ", report.Issues)}");
        }
    }

    private static string Sha256Hex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
