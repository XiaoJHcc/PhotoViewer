using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PhotoViewer.Core.RawDevelop;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>RD-M1 LCP 全文件 MD5、内容寻址 Profile 目录与中立备份包契约自检；全部数据落在传入临时根内。</summary>
internal static class RawDevelopProfileCatalogChecks
{
    private const string AbcMd5 = "900150983CD24FB0D6963F7D28E17F72";

    internal static Task RunAsync(Checks c, string root)
        => RunCoreAsync(c, root, CancellationToken.None);

    private static async Task RunCoreAsync(Checks c, string root, CancellationToken cancellationToken)
    {
        string baseDir = Path.Combine(root, "raw-develop-profiles");
        Directory.CreateDirectory(baseDir);

        await CheckLcpDigestAndAliasAsync(c, baseDir, cancellationToken).ConfigureAwait(false);
        await CheckDedupAndSameNameDifferentContentAsync(c, baseDir, cancellationToken).ConfigureAwait(false);
        await CheckDcpFingerprintInjectionAsync(c, baseDir, cancellationToken).ConfigureAwait(false);
        await CheckIndexSchemaCorruptionAndAtomicUpdateAsync(c, baseDir, cancellationToken).ConfigureAwait(false);
        await CheckCrossInstanceConcurrentImportAsync(c, baseDir, cancellationToken).ConfigureAwait(false);
        await CheckBackupRoundTripAndNoOverwriteAsync(c, baseDir, cancellationToken).ConfigureAwait(false);
        await CheckPackageTamperAndZipSlipRejectionAsync(c, baseDir, cancellationToken).ConfigureAwait(false);
        await CheckPackageLimitsAsync(c, baseDir, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CheckLcpDigestAndAliasAsync(Checks c, string baseDir, CancellationToken ct)
    {
        c.Section("RD-M1 LCP 全文件 MD5 大写 hex 与原始 alias");
        string dir = Path.Combine(baseDir, "lcp-md5");
        string catalogRoot = Path.Combine(dir, "catalog");
        string srcDir = Path.Combine(dir, "src");
        Directory.CreateDirectory(srcDir);
        var catalog = new ProfileCatalog(catalogRoot);

        string abcPath = Path.Combine(srcDir, "Lens A.lcp");
        await File.WriteAllBytesAsync(abcPath, Encoding.UTF8.GetBytes("abc"), ct);
        string knownMd5 = await LcpProfileDigest.ComputeAsync(new LocalFileRef(abcPath), ct);
        c.Equal("已知内容 abc 的 LCP MD5 大写 hex", AbcMd5, knownMd5);

        var random = new Random(20261222);
        byte[] large = new byte[256 * 1024 + 37];
        random.NextBytes(large);
        string largePath = Path.Combine(srcDir, "Lens Large.LCP");
        await File.WriteAllBytesAsync(largePath, large, ct);
        string largeMd5 = Convert.ToHexString(MD5.HashData(large));
        c.Equal("跨多块大文件流式 MD5 与整文件 MD5 一致",
            largeMd5, await LcpProfileDigest.ComputeAsync(new LocalFileRef(largePath), ct));
        c.Equal("非 Seek 协议流包装仍按 OpenMetadataReadAsync 计算全文件 MD5",
            largeMd5,
            await LcpProfileDigest.ComputeAsync(
                new TestFileRef("Lens Large.LCP", _ => Task.FromResult<Stream>(new NonSeekableReadStream(
                    new MemoryStream(large)))), ct));

        string md5NamedPath = Path.Combine(srcDir, AbcMd5 + ".lcp");
        byte[] decoyContent = Encoding.UTF8.GetBytes("content differs from filename md5");
        await File.WriteAllBytesAsync(md5NamedPath, decoyContent, ct);
        string decoyDigest = await LcpProfileDigest.ComputeAsync(new LocalFileRef(md5NamedPath), ct);
        c.Equal("文件名本身是 MD5 也不替代文件内容摘要", Convert.ToHexString(MD5.HashData(decoyContent)), decoyDigest);
        c.True("MD5 文件名诱饵摘要不同于文件名", decoyDigest != AbcMd5);

        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await c.ThrowsAssignableAsync<OperationCanceledException>(
                "预取消令牌中断 LCP 摘要计算",
                () => LcpProfileDigest.ComputeAsync(new LocalFileRef(abcPath), cts.Token));
            await c.ThrowsAssignableAsync<OperationCanceledException>(
                "预取消令牌中断 LCP 导入",
                () => catalog.ImportAsync(new LocalFileRef(abcPath), cts.Token));
        }

        var imported = await catalog.ImportAsync(new LocalFileRef(abcPath), ct);
        c.True("首次导入标记为新增", imported.Added);
        c.Equal("LCP 条目 kind 为 Lcp", RawProfileKind.Lcp, imported.Entry.Kind);
        c.Equal("LCP 保留原始文件名 alias（含空格）", "Lens A.lcp", imported.Entry.Alias);
        c.Equal("LCP 条目 name 取原始文件名 stem", "Lens A", imported.Entry.Name);
        c.Equal("LCP 条目 fileName 为 <大写MD5>.lcp", AbcMd5 + ".lcp", imported.Entry.FileName);
        c.True("LCP 条目 uniqueCameraModel 为 null", imported.Entry.UniqueCameraModel is null);
        c.True("LCP 的 CameraProfileDigest 与 RenderDataFingerprint 均为 null",
            imported.Entry.CameraProfileDigest is null && imported.Entry.RenderDataFingerprint is null);
        string blobPath = Path.Combine(catalogRoot, AbcMd5 + ".lcp");
        c.True("内容寻址文件 <digest>.lcp 落盘", File.Exists(blobPath));
        c.Bytes("落盘内容与原 LCP 字节一致", Encoding.UTF8.GetBytes("abc"), await File.ReadAllBytesAsync(blobPath, ct));

        using (var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(catalog.IndexPath, ct)))
        {
            var rootEl = doc.RootElement;
            c.Equal("索引根 schemaVersion=1", 1, rootEl.GetProperty("schemaVersion").GetInt32());
            var first = rootEl.GetProperty("entries")[0];
            c.Equal("索引 JSON kind 为 lcp", "lcp", first.GetProperty("kind").GetString());
            c.Equal("索引 JSON digest 为 MD5 大写 hex", AbcMd5, first.GetProperty("digest").GetString());
            c.Equal("索引 JSON fileName 字段", AbcMd5 + ".lcp", first.GetProperty("fileName").GetString());
            c.Equal("索引 JSON alias 字段", "Lens A.lcp", first.GetProperty("alias").GetString());
            c.Equal("索引 JSON name 字段", "Lens A", first.GetProperty("name").GetString());
            c.True("索引 JSON LCP 语义指纹字段显式为 null",
                first.GetProperty("cameraProfileDigest").ValueKind == JsonValueKind.Null
                && first.GetProperty("renderDataFingerprint").ValueKind == JsonValueKind.Null);
        }

        var upper = await catalog.ImportAsync(new LocalFileRef(largePath), ct);
        c.True("大写扩展名 .LCP 识别为 LCP 且 fileName 统一小写扩展", upper.Entry.FileName.EndsWith(".lcp", StringComparison.Ordinal)
            && upper.Entry.Kind == RawProfileKind.Lcp);
        c.Equal("大写 .LCP 的 MD5 正确", largeMd5, upper.Entry.Digest);
        c.NoTempArtifacts("LCP 导入后目录无临时残留", catalogRoot);
    }

    private static async Task CheckDedupAndSameNameDifferentContentAsync(
        Checks c,
        string baseDir,
        CancellationToken ct)
    {
        c.Section("RD-M1 同内容重复导入去重与同名不同内容并存");
        string dir = Path.Combine(baseDir, "dedup-coexist");
        string catalogRoot = Path.Combine(dir, "catalog");
        var catalog = new ProfileCatalog(catalogRoot);

        string src1 = Path.Combine(dir, "src1", "Camera.lcp");
        string src2 = Path.Combine(dir, "src2", "Camera.lcp");
        byte[] contentA = Encoding.UTF8.GetBytes("lens-profile-payload-A");
        byte[] contentB = Encoding.UTF8.GetBytes("lens-profile-payload-B-different");
        await WriteSourceAsync(src1, contentA, ct);
        await WriteSourceAsync(src2, contentB, ct);

        var firstA = await catalog.ImportAsync(new LocalFileRef(src1), ct);
        var againSamePath = await catalog.ImportAsync(new LocalFileRef(src1), ct);
        c.True("同路径重复导入 Added=false", !againSamePath.Added && againSamePath.Entry.Digest == firstA.Entry.Digest);
        c.Equal("同内容重复导入后索引只有 1 条", 1, (await catalog.GetEntriesAsync(ct)).Count);

        string renamedAliasPath = Path.Combine(dir, "src3", "Renamed Alias.lcp");
        await WriteSourceAsync(renamedAliasPath, contentA, ct);
        var renamedAliasImport = await catalog.ImportAsync(new LocalFileRef(renamedAliasPath), ct);
        var afterAlias = await catalog.GetEntriesAsync(ct);
        c.True("不同文件名同内容仍去重且保留最新原始 alias",
            !renamedAliasImport.Added && afterAlias.Count == 1 && afterAlias[0].Alias == "Renamed Alias.lcp");
        c.Equal("去重后内容寻址 blob 仅 1 个", 1, Directory.GetFiles(catalogRoot, "*.lcp").Length);

        string sameNameRoot = Path.Combine(dir, "catalog-same-name");
        var sameNameCatalog = new ProfileCatalog(sameNameRoot);
        var firstSameA = await sameNameCatalog.ImportAsync(new LocalFileRef(src1), ct);
        var firstB = await sameNameCatalog.ImportAsync(new LocalFileRef(src2), ct);
        c.True("同名不同内容各自新增条目", firstSameA.Added && firstB.Added && firstB.Entry.Digest != firstSameA.Entry.Digest);
        var entries = await sameNameCatalog.GetEntriesAsync(ct);
        c.Equal("同名不同内容并存为 2 条索引", 2, entries.Count);
        c.True("两条同名 alias 均为 Camera.lcp", entries.All(e => e.Alias == "Camera.lcp"));
        c.True("两条同名不同内容 digest 不同", entries.Select(e => e.Digest).Distinct(StringComparer.Ordinal).Count() == 2);
        c.Equal("内容寻址 blob 共 2 个 .lcp", 2, Directory.GetFiles(sameNameRoot, "*.lcp").Length);
        c.Bytes("Camera.lcp A 原始文件未被覆盖", contentA, await File.ReadAllBytesAsync(src1, ct));
        c.Bytes("Camera.lcp B 原始文件未被覆盖", contentB, await File.ReadAllBytesAsync(src2, ct));
        foreach (var entry in entries)
        {
            c.True($"条目 {entry.Digest[..8]} 内容复核通过", await sameNameCatalog.VerifyContentAsync(entry, ct));
        }

        c.NoTempArtifacts("同名并存目录无 .tmp/.bak 残留", sameNameRoot);
    }

    private static async Task CheckDcpFingerprintInjectionAsync(
        Checks c,
        string baseDir,
        CancellationToken ct)
    {
        c.Section("RD-M1 DCP 摘要独立端口注入与语义指纹持久化");
        string dir = Path.Combine(baseDir, "dcp-injection");
        string srcPath = Path.Combine(dir, "src", "AdobeStyle.dcp");
        byte[] dcpBytes = Encoding.UTF8.GetBytes("fake-dcp-binary-bytes-001");
        await WriteSourceAsync(srcPath, dcpBytes, ct);

        var withoutPort = new ProfileCatalog(Path.Combine(dir, "catalog-no-port"));
        await c.ThrowsExactAsync<InvalidOperationException>(
            "未注入 IDcpProfileFingerprint 时导入 DCP 显式抛错",
            () => withoutPort.ImportAsync(new LocalFileRef(srcPath), ct));
        c.True("未注入端口失败时不生成索引", !File.Exists(withoutPort.IndexPath));
        CheckNoTempLeftovers(c, "未注入端口失败时无临时文件残留", withoutPort.RootDirectory);

        var fake = new RecordingDcpFingerprint(content => StandardDcpFingerprint(
            "Injected Sony Standard", "ILCE-7M4", content));
        var catalog = new ProfileCatalog(Path.Combine(dir, "catalog"), fake);
        var result = await catalog.ImportAsync(new LocalFileRef(srcPath), ct);

        c.Equal("DCP 摘要端口调用 1 次", 1, fake.CallCount);
        c.Bytes("DCP 摘要端口收到完整原始文件字节", dcpBytes, fake.Received[0]);
        c.Equal("DCP 条目 kind 为 Dcp", RawProfileKind.Dcp, result.Entry.Kind);
        c.Equal("DCP 条目 name 来自注入摘要 Name", "Injected Sony Standard", result.Entry.Name);
        c.Equal("DCP 条目 uniqueCameraModel 来自注入摘要", "ILCE-7M4", result.Entry.UniqueCameraModel);
        string expectedDigest = Convert.ToHexString(MD5.HashData(dcpBytes));
        c.Equal("DCP 内容寻址 digest 仍为全文件 MD5", expectedDigest, result.Entry.Digest);
        c.Equal("DCP CameraProfileDigest 保存 fingerprint.Full",
            Md5WithPrefix("full:", dcpBytes), result.Entry.CameraProfileDigest);
        c.Equal("DCP RenderDataFingerprint 保存 fingerprint.Render",
            Md5WithPrefix("render:", dcpBytes), result.Entry.RenderDataFingerprint);
        c.True("语义指纹与全文件内容 MD5 各自独立保留", result.Entry.CameraProfileDigest != result.Entry.Digest);
        c.Equal("DCP 条目 fileName 为 <digest>.dcp", expectedDigest + ".dcp", result.Entry.FileName);
        c.Equal("DCP 保留原始文件名 alias", "AdobeStyle.dcp", result.Entry.Alias);
        c.Bytes("DCP 落盘内容与原文件一致", dcpBytes, await File.ReadAllBytesAsync(catalog.GetContentPath(result.Entry), ct));

        using (var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(catalog.IndexPath, ct)))
        {
            var first = doc.RootElement.GetProperty("entries")[0];
            c.Equal("索引 JSON 保存 cameraProfileDigest", result.Entry.CameraProfileDigest,
                first.GetProperty("cameraProfileDigest").GetString());
            c.Equal("索引 JSON 保存 renderDataFingerprint", result.Entry.RenderDataFingerprint,
                first.GetProperty("renderDataFingerprint").GetString());
        }

        var secondFake = new RecordingDcpFingerprint(content => StandardDcpFingerprint(
            "Same Name", "ILCE-7M4", content));
        string secondDcpPath = await WriteSourceAsync(Path.Combine(dir, "src2", "Another.dcp"), Encoding.UTF8.GetBytes("dcp-v2"), ct);
        var secondFakeResult = await new ProfileCatalog(catalog.RootDirectory, secondFake)
            .ImportAsync(new LocalFileRef(secondDcpPath), ct);
        c.True("不同内容 DCP 同名显示仍并存且语义指纹不同", secondFakeResult.Added
            && (await catalog.GetEntriesAsync(ct)).Count == 2
            && secondFakeResult.Entry.CameraProfileDigest != result.Entry.CameraProfileDigest);

        var lowercasePort = new RecordingDcpFingerprint(content =>
        {
            var std = StandardDcpFingerprint(null, null, content);
            return std with { Full = std.Full.ToLowerInvariant(), Render = std.Render!.ToLowerInvariant(), Name = "  " };
        });
        var canonicalResult = await new ProfileCatalog(Path.Combine(dir, "catalog-canonical"), lowercasePort)
            .ImportAsync(new LocalFileRef(srcPath), ct);
        c.True("端口返回小写 hex 归一化为大写且空 Name 回退 alias stem",
            canonicalResult.Entry.CameraProfileDigest == result.Entry.CameraProfileDigest
            && canonicalResult.Entry.RenderDataFingerprint == result.Entry.RenderDataFingerprint
            && canonicalResult.Entry.Name == "AdobeStyle");

        var invalidPort = new RecordingDcpFingerprint(_ => new DcpProfileFingerprint("x", "not-md5", "also-bad", "m"));
        var invalidCatalog = new ProfileCatalog(Path.Combine(dir, "catalog-bad-port"), invalidPort);
        await c.ThrowsExactAsync<ProfileCatalogException>(
            "DCP 端口返回非 MD5 的 Full/Render 时拒绝导入",
            () => invalidCatalog.ImportAsync(new LocalFileRef(srcPath), ct));
        c.True("非 MD5 语义指纹失败时不落索引", !File.Exists(invalidCatalog.IndexPath));
        CheckNoTempLeftovers(c, "非 MD5 语义指纹失败时无临时残留", invalidCatalog.RootDirectory);
        c.NoTempArtifacts("DCP 导入目录无临时文件残留", catalog.RootDirectory);
    }

    private static async Task CheckIndexSchemaCorruptionAndAtomicUpdateAsync(
        Checks c,
        string baseDir,
        CancellationToken ct)
    {
        c.Section("RD-M1 索引 schemaVersion/损坏显式失败与原子更新");
        string dir = Path.Combine(baseDir, "index-atomic");
        string freshRoot = Path.Combine(dir, "fresh");
        var fresh = new ProfileCatalog(freshRoot);
        c.Equal("索引不存在时读取为空列表", 0, (await fresh.GetEntriesAsync(ct)).Count);
        c.True("纯读取不主动落盘索引文件", !File.Exists(fresh.IndexPath));

        string corruptJsonRoot = Path.Combine(dir, "corrupt-json");
        Directory.CreateDirectory(corruptJsonRoot);
        byte[] corruptBytes = Encoding.UTF8.GetBytes("{ broken-json");
        await File.WriteAllBytesAsync(Path.Combine(corruptJsonRoot, ProfileCatalog.IndexFileName), corruptBytes, ct);
        var corruptJsonCatalog = new ProfileCatalog(corruptJsonRoot);
        await c.ThrowsExactAsync<ProfileCatalogIndexException>(
            "非法 JSON 索引读取显式抛 ProfileCatalogIndexException",
            () => corruptJsonCatalog.GetEntriesAsync(ct));
        string newSourcePath = Path.Combine(dir, "corrupt-src.lcp");
        await WriteSourceAsync(newSourcePath, Encoding.UTF8.GetBytes("abc"), ct);
        await c.ThrowsExactAsync<ProfileCatalogIndexException>(
            "损坏索引上导入显式失败而非静默重建",
            () => corruptJsonCatalog.ImportAsync(new LocalFileRef(newSourcePath), ct));
        c.Bytes("损坏索引字节未被覆盖或篡改", corruptBytes, await File.ReadAllBytesAsync(corruptJsonCatalog.IndexPath, ct));

        string validDcpEntry =
            "{\"kind\":\"dcp\",\"name\":\"d\",\"digest\":\"" + AbcMd5 + "\",\"fileName\":\"" + AbcMd5
            + ".dcp\",\"alias\":\"d.dcp\",\"uniqueCameraModel\":\"M\",\"cameraProfileDigest\":\"" + AbcMd5
            + "\",\"renderDataFingerprint\":\"" + AbcMd5 + "\"}";
        var schemaCases = new (string Label, string Json)[]
        {
            ("schemaVersion=2 拒绝", "{\"schemaVersion\":2,\"entries\":[]}"),
            ("缺失 schemaVersion 拒绝", "{\"entries\":[]}"),
            ("entries 为 null 拒绝", "{\"schemaVersion\":1,\"entries\":null}"),
            ("条目 fileName 与 digest 不符拒绝",
                "{\"schemaVersion\":1,\"entries\":[{\"kind\":\"lcp\",\"name\":\"a\",\"digest\":\"" + AbcMd5
                + "\",\"fileName\":\"other.lcp\",\"alias\":\"a.lcp\",\"uniqueCameraModel\":null}]}"),
            ("条目 fileName 路径越界拒绝",
                "{\"schemaVersion\":1,\"entries\":[{\"kind\":\"lcp\",\"name\":\"a\",\"digest\":\"" + AbcMd5
                + "\",\"fileName\":\"../" + AbcMd5 + ".lcp\",\"alias\":\"a.lcp\",\"uniqueCameraModel\":null}]}"),
            ("条目 digest 非大写 MD5 拒绝",
                "{\"schemaVersion\":1,\"entries\":[{\"kind\":\"lcp\",\"name\":\"a\",\"digest\":\"" + AbcMd5.ToLowerInvariant()
                + "\",\"fileName\":\"" + AbcMd5.ToLowerInvariant() + ".lcp\",\"alias\":\"a.lcp\",\"uniqueCameraModel\":null}]}"),
            ("条目 alias 路径越界拒绝",
                "{\"schemaVersion\":1,\"entries\":[{\"kind\":\"lcp\",\"name\":\"a\",\"digest\":\"" + AbcMd5
                + "\",\"fileName\":\"" + AbcMd5 + ".lcp\",\"alias\":\"../a.lcp\",\"uniqueCameraModel\":null}]}"),
            ("条目重复内容键拒绝",
                "{\"schemaVersion\":1,\"entries\":["
                + "{\"kind\":\"lcp\",\"name\":\"a\",\"digest\":\"" + AbcMd5 + "\",\"fileName\":\"" + AbcMd5
                + ".lcp\",\"alias\":\"a.lcp\",\"uniqueCameraModel\":null},"
                + "{\"kind\":\"lcp\",\"name\":\"b\",\"digest\":\"" + AbcMd5 + "\",\"fileName\":\"" + AbcMd5
                + ".lcp\",\"alias\":\"b.lcp\",\"uniqueCameraModel\":null}]}"),
            ("DCP 缺失 cameraProfileDigest 拒绝",
                "{\"schemaVersion\":1,\"entries\":[" + validDcpEntry.Replace("\"cameraProfileDigest\":\"" + AbcMd5 + "\",", string.Empty) + "]}"),
            ("DCP renderDataFingerprint 为 null 拒绝",
                "{\"schemaVersion\":1,\"entries\":[" + validDcpEntry.Replace("\"renderDataFingerprint\":\"" + AbcMd5 + "\"", "\"renderDataFingerprint\":null") + "]}"),
            ("DCP cameraProfileDigest 小写拒绝",
                "{\"schemaVersion\":1,\"entries\":[" + validDcpEntry.Replace("\"cameraProfileDigest\":\"" + AbcMd5 + "\"", "\"cameraProfileDigest\":\"" + AbcMd5.ToLowerInvariant() + "\"") + "]}"),
            ("LCP 携带非空 cameraProfileDigest 拒绝",
                "{\"schemaVersion\":1,\"entries\":[{\"kind\":\"lcp\",\"name\":\"a\",\"digest\":\"" + AbcMd5
                + "\",\"fileName\":\"" + AbcMd5 + ".lcp\",\"alias\":\"a.lcp\",\"uniqueCameraModel\":null,\"cameraProfileDigest\":\"" + AbcMd5 + "\"}]}"),
            ("LCP 携带非空 renderDataFingerprint 拒绝",
                "{\"schemaVersion\":1,\"entries\":[{\"kind\":\"lcp\",\"name\":\"a\",\"digest\":\"" + AbcMd5
                + "\",\"fileName\":\"" + AbcMd5 + ".lcp\",\"alias\":\"a.lcp\",\"uniqueCameraModel\":null,\"renderDataFingerprint\":\"" + AbcMd5 + "\"}]}"),
        };
        for (int i = 0; i < schemaCases.Length; i++)
        {
            string caseRoot = Path.Combine(dir, $"bad-schema-{i}");
            Directory.CreateDirectory(caseRoot);
            byte[] badBytes = Encoding.UTF8.GetBytes(schemaCases[i].Json);
            string indexPath = Path.Combine(caseRoot, ProfileCatalog.IndexFileName);
            await File.WriteAllBytesAsync(indexPath, badBytes, ct);
            var caseCatalog = new ProfileCatalog(caseRoot);
            await c.ThrowsExactAsync<ProfileCatalogIndexException>(
                schemaCases[i].Label,
                () => caseCatalog.GetEntriesAsync(ct));
            c.Bytes(schemaCases[i].Label + " 不改写坏索引", badBytes, await File.ReadAllBytesAsync(indexPath, ct));
        }

        string atomicRoot = Path.Combine(dir, "atomic-catalog");
        var atomicCatalog = new ProfileCatalog(atomicRoot);
        var readerErrors = new ConcurrentQueue<Exception>();
        using var readerCts = new CancellationTokenSource();
        Task[] readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!readerCts.IsCancellationRequested)
            {
                try
                {
                    var snapshot = await atomicCatalog.GetEntriesAsync();
                    if (snapshot.Select(e => e.FileName).Distinct(StringComparer.Ordinal).Count() != snapshot.Count)
                        throw new InvalidOperationException("读取到重复或撕裂索引");
                }
                catch (OperationCanceledException) when (readerCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    readerErrors.Enqueue(ex);
                    break;
                }
            }
        })).ToArray();

        for (int i = 0; i < 12; i++)
        {
            byte[] payload = Encoding.UTF8.GetBytes("atomic-profile-content-" + i);
            string src = await WriteSourceAsync(Path.Combine(dir, $"atomic-src-{i}", $"p{i}.lcp"), payload, ct);
            await atomicCatalog.ImportAsync(new LocalFileRef(src), ct);
        }

        readerCts.Cancel();
        await Task.WhenAll(readers);
        c.True("并发读取期间原子替换不出现半截 JSON", readerErrors.IsEmpty,
            readerErrors.TryPeek(out var error) ? error.ToString() : string.Empty);
        c.Equal("原子更新后 12 条索引全部保留", 12, (await atomicCatalog.GetEntriesAsync(ct)).Count);
        c.NoTempArtifacts("原子更新后无 .tmp/.bak 残留", atomicRoot);
        using (var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(atomicCatalog.IndexPath, ct)))
        {
            c.Equal("更新后索引 schemaVersion 仍为 1", 1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            c.Equal("更新后索引 entries 数量为 12", 12, doc.RootElement.GetProperty("entries").GetArrayLength());
        }
    }

    private static async Task CheckCrossInstanceConcurrentImportAsync(
        Checks c,
        string baseDir,
        CancellationToken ct)
    {
        c.Section("RD-M1 同根多实例共享进程级锁并发导入/合并");
        string dir = Path.Combine(baseDir, "cross-instance-lock");
        string sharedRoot = Path.Combine(dir, "shared-catalog");
        var catalog1 = new ProfileCatalog(sharedRoot, new RecordingDcpFingerprint(content => StandardDcpFingerprint("DCP1", "U1", content)));
        var catalog2 = new ProfileCatalog(sharedRoot + Path.DirectorySeparatorChar, new RecordingDcpFingerprint(content => StandardDcpFingerprint("DCP1", "U1", content)));

        async Task ImportBatchAsync(ProfileCatalog catalog, string tag)
        {
            for (int i = 0; i < 12; i++)
            {
                string lcp = await WriteSourceAsync(
                    Path.Combine(dir, tag, $"lcp-{i}.lcp"), Encoding.UTF8.GetBytes($"{tag}-lcp-{i}"), ct);
                await catalog.ImportAsync(new LocalFileRef(lcp), ct);
            }

            for (int i = 0; i < 4; i++)
            {
                string dcp = await WriteSourceAsync(
                    Path.Combine(dir, tag, $"dcp-{i}.dcp"), Encoding.UTF8.GetBytes($"{tag}-dcp-{i}"), ct);
                await catalog.ImportAsync(new LocalFileRef(dcp), ct);
            }
        }

        await Task.WhenAll(ImportBatchAsync(catalog1, "inst1"), ImportBatchAsync(catalog2, "inst2"));
        var merged = await catalog1.GetEntriesAsync(ct);
        c.Equal("两个实例并发导入 32 个不同文件后全部条目保留（无读改写丢条目）", 32, merged.Count);
        c.Equal("32 个 digest 全部唯一", 32, merged.Select(e => e.Digest).Distinct(StringComparer.Ordinal).Count());
        bool allBlobsValid = true;
        foreach (var entry in merged)
        {
            if (!await catalog2.VerifyContentAsync(entry, ct)) allBlobsValid = false;
        }

        c.True("并发合并后全部内容寻址 blob 复核通过", allBlobsValid);
        c.NoTempArtifacts("多实例并发导入后无 .tmp/.bak 残留", sharedRoot);
    }

    private static async Task CheckBackupRoundTripAndNoOverwriteAsync(
        Checks c,
        string baseDir,
        CancellationToken ct)
    {
        c.Section("RD-M1 中立备份包往返、DCP 指纹复核与不覆盖");
        string dir = Path.Combine(baseDir, "backup-roundtrip");
        string catalogAPath = Path.Combine(dir, "catalogA");
        var fingerprintA = new RecordingDcpFingerprint(content => StandardDcpFingerprint(
            "Sony Standard DCP", "ILCE-7CM2", content));
        var catalogA = new ProfileCatalog(catalogAPath, fingerprintA);

        byte[] lcp1Bytes = Encoding.UTF8.GetBytes("lcp-one-content");
        byte[] lcp2Bytes = Encoding.UTF8.GetBytes("lcp-two-content");
        byte[] dcpBytes = Encoding.UTF8.GetBytes("dcp-camera-profile-content");
        string lcp1Src = await WriteSourceAsync(Path.Combine(dir, "srcA", "人像 50mm.lcp"), lcp1Bytes, ct);
        string lcp2Src = await WriteSourceAsync(Path.Combine(dir, "srcA", "Wide.lcp"), lcp2Bytes, ct);
        string dcpSrc = await WriteSourceAsync(Path.Combine(dir, "srcA", "Camera Color.dcp"), dcpBytes, ct);

        await catalogA.ImportAsync(new LocalFileRef(lcp1Src), ct);
        await catalogA.ImportAsync(new LocalFileRef(lcp2Src), ct);
        await catalogA.ImportAsync(new LocalFileRef(dcpSrc), ct);

        await File.WriteAllBytesAsync(Path.Combine(catalogAPath, "unindexed.lcp"), Encoding.UTF8.GetBytes("stray"), ct);
        await File.WriteAllBytesAsync(Path.Combine(catalogAPath, "notes.txt"), Encoding.UTF8.GetBytes("notes"), ct);

        string backupZip = Path.Combine(dir, "backups", "profiles-backup.zip");
        await ProfileBackupPackage.ExportAsync(catalogA, backupZip, ct);
        byte[] originalZipBytes = await File.ReadAllBytesAsync(backupZip, ct);
        c.True("备份 zip 已生成且非空", originalZipBytes.Length > 0);

        using (var archive = ZipFile.OpenRead(backupZip))
        {
            c.Equal("备份包只含 3 个已导入内容文件 + manifest", 4, archive.Entries.Count);
            c.True("备份 zip 所有条目均为根级纯文件名", archive.Entries.All(e =>
                e.FullName == Path.GetFileName(e.FullName) && !e.FullName.Contains('/') && !e.FullName.Contains('\\')));
            c.True("备份 zip 不打包未导入索引的散落文件",
                archive.GetEntry("unindexed.lcp") is null && archive.GetEntry("notes.txt") is null);

            byte[] manifestBytes = await ReadZipEntryBytesAsync(archive.GetEntry(ProfileBackupPackage.ManifestEntryName)!);
            using var manifestDoc = JsonDocument.Parse(manifestBytes);
            var root = manifestDoc.RootElement;
            c.Equal("manifest schemaVersion=1", 1, root.GetProperty("schemaVersion").GetInt32());
            c.Equal("manifest packageKind 为中立标识", ProfileBackupPackage.PackageKind, root.GetProperty("packageKind").GetString());
            c.True("manifest 不虚构授权或许可证字段",
                !root.TryGetProperty("license", out _) && !root.TryGetProperty("authorization", out _));
            foreach (var item in root.GetProperty("entries").EnumerateArray())
            {
                string contentFile = item.GetProperty("contentFile").GetString()!;
                c.True($"manifest 引用内容条目存在：{contentFile}", archive.GetEntry(contentFile) is not null);
                if (item.GetProperty("kind").GetString() == "dcp")
                {
                    c.True("manifest DCP 携带 32 位大写 cameraProfileDigest 与 renderDataFingerprint",
                        item.GetProperty("cameraProfileDigest").GetString() == Md5WithPrefix("full:", dcpBytes)
                        && item.GetProperty("renderDataFingerprint").GetString() == Md5WithPrefix("render:", dcpBytes));
                }
                else
                {
                    c.True("manifest LCP 语义指纹字段为 null",
                        item.GetProperty("cameraProfileDigest").ValueKind == JsonValueKind.Null
                        && item.GetProperty("renderDataFingerprint").ValueKind == JsonValueKind.Null);
                }
            }
        }

        await c.ThrowsExactAsync<ProfilePackageException>(
            "导出到已存在 zip 路径拒绝覆盖",
            () => ProfileBackupPackage.ExportAsync(catalogA, backupZip, ct));
        c.Bytes("被拒绝的覆盖尝试后原 zip 字节不变", originalZipBytes, await File.ReadAllBytesAsync(backupZip, ct));

        byte[] lcp1SrcBefore = await File.ReadAllBytesAsync(lcp1Src, ct);
        await c.ThrowsExactAsync<ProfilePackageException>(
            "导出目标等于源输入文件时拒绝覆盖输入",
            () => ProfileBackupPackage.ExportAsync(catalogA, lcp1Src, ct));
        c.Bytes("源输入文件未被备份导出改写", lcp1SrcBefore, await File.ReadAllBytesAsync(lcp1Src, ct));

        // 含 DCP 的包在无端口目录明确失败；LCP-only 包可无端口导入
        string catalogBPath = Path.Combine(dir, "catalogB-no-port");
        var catalogBNoPort = new ProfileCatalog(catalogBPath);
        await c.ThrowsExactAsync<ProfilePackageException>(
            "含 DCP 的包在无 IDcpProfileFingerprint 目录明确失败",
            () => ProfileBackupPackage.ImportAsync(catalogBNoPort, backupZip, ct));
        c.True("无端口拒绝含 DCP 包后目录零索引零 blob",
            !File.Exists(catalogBNoPort.IndexPath) && (!Directory.Exists(catalogBPath)
                || (Directory.GetFiles(catalogBPath, "*.dcp").Length == 0
                    && Directory.GetFiles(catalogBPath, "*.lcp").Length == 0)));

        string lcpOnlyZip = Path.Combine(dir, "backups", "lcp-only.zip");
        string lcpOnlyCatalogRoot = Path.Combine(dir, "lcp-only-source");
        var lcpOnlySource = new ProfileCatalog(lcpOnlyCatalogRoot);
        await lcpOnlySource.ImportAsync(new LocalFileRef(lcp1Src), ct);
        await lcpOnlySource.ImportAsync(new LocalFileRef(lcp2Src), ct);
        await ProfileBackupPackage.ExportAsync(lcpOnlySource, lcpOnlyZip, ct);
        var lcpOnlyImport = await ProfileBackupPackage.ImportAsync(catalogBNoPort, lcpOnlyZip, ct);
        c.Equal("LCP-only 包无端口导入成功", 2, lcpOnlyImport.AddedCount);
        c.True("LCP-only 导入后语义指纹仍为 null",
            (await catalogBNoPort.GetEntriesAsync(ct)).All(e => e.CameraProfileDigest is null && e.RenderDataFingerprint is null));

        var fingerprintB = new RecordingDcpFingerprint(content => StandardDcpFingerprint(
            "Sony Standard DCP", "ILCE-7CM2", content));
        var catalogB = new ProfileCatalog(Path.Combine(dir, "catalogB"), fingerprintB);
        var importResult = await ProfileBackupPackage.ImportAsync(catalogB, backupZip, ct);
        c.Equal("注入匹配指纹端口后含 DCP 包导入新增 3 条", 3, importResult.AddedCount);
        c.Equal("首次导入备份包去重计数为 0", 0, importResult.ExistingCount);
        c.True("导入含 DCP 包时重新调用端口重算指纹", fingerprintB.CallCount >= 1);
        var entriesA = await catalogA.GetEntriesAsync(ct);
        var entriesB = await catalogB.GetEntriesAsync(ct);
        c.True("zip 往返后条目元数据（含语义指纹、alias、uniqueCameraModel）一致",
            entriesA.SequenceEqual(entriesB));
        foreach (var entry in entriesB)
        {
            c.True($"往返内容复核通过 {entry.FileName}", await catalogB.VerifyContentAsync(entry, ct));
        }
        c.Bytes("往返后 LCP 字节完全一致", lcp1Bytes, await File.ReadAllBytesAsync(
            Path.Combine(catalogB.RootDirectory, GetEntryFileName(entriesB, lcp1Bytes)), ct));

        var secondImport = await ProfileBackupPackage.ImportAsync(catalogB, backupZip, ct);
        c.Equal("重复导入同一备份包全部去重", 0, secondImport.AddedCount);
        c.Equal("重复导入同一备份包已有计数为 3", 3, secondImport.ExistingCount);
        c.Equal("重复导入后索引仍为 3 条", 3, (await catalogB.GetEntriesAsync(ct)).Count);

        // 导出 DCP 复核：陈旧元数据或未注入端口均拒绝
        string staleRoot = Path.Combine(dir, "catalog-stale-meta");
        var staleCatalog = new ProfileCatalog(staleRoot, new RecordingDcpFingerprint(content => StandardDcpFingerprint("StaleTest", "U", content)));
        await staleCatalog.ImportAsync(new LocalFileRef(dcpSrc), ct);
        var indexNode = JsonNode.Parse(await File.ReadAllBytesAsync(staleCatalog.IndexPath, ct))!;
        indexNode["entries"]![0]!["name"] = "手工改坏的陈旧名称";
        await File.WriteAllBytesAsync(staleCatalog.IndexPath, Encoding.UTF8.GetBytes(indexNode.ToJsonString()), ct);
        string staleZip = Path.Combine(dir, "stale.zip");
        await c.ThrowsExactAsync<ProfilePackageException>(
            "导出时重算发现 DCP 名称与元数据陈旧不一致而拒绝",
            () => ProfileBackupPackage.ExportAsync(staleCatalog, staleZip, ct));
        c.True("陈旧 DCP 元数据导出失败不生成 zip", !File.Exists(staleZip));

        string semanticTamperRoot = Path.Combine(dir, "catalog-stale-digest");
        var semanticTamperCatalog = new ProfileCatalog(semanticTamperRoot, new RecordingDcpFingerprint(content => StandardDcpFingerprint("StaleTest", "U", content)));
        await semanticTamperCatalog.ImportAsync(new LocalFileRef(dcpSrc), ct);
        var indexNode2 = JsonNode.Parse(await File.ReadAllBytesAsync(semanticTamperCatalog.IndexPath, ct))!;
        indexNode2["entries"]![0]!["cameraProfileDigest"] = Md5WithPrefix("different", dcpBytes);
        await File.WriteAllBytesAsync(semanticTamperCatalog.IndexPath, Encoding.UTF8.GetBytes(indexNode2.ToJsonString()), ct);
        await c.ThrowsExactAsync<ProfilePackageException>(
            "导出时重算发现 DCP cameraProfileDigest 不一致而拒绝",
            () => ProfileBackupPackage.ExportAsync(semanticTamperCatalog, Path.Combine(dir, "stale2.zip"), ct));

        var noPortReaderOfDcpCatalog = new ProfileCatalog(staleRoot);
        await c.ThrowsExactAsync<ProfilePackageException>(
            "目录含 DCP 时无端口实例导出拒绝（无法重算语义指纹）",
            () => ProfileBackupPackage.ExportAsync(noPortReaderOfDcpCatalog, Path.Combine(dir, "no-port-export.zip"), ct));

        string localCorruptDir = Path.Combine(dir, "local-corrupt");
        var localCorruptCatalog = new ProfileCatalog(localCorruptDir);
        var importedOne = await localCorruptCatalog.ImportAsync(new LocalFileRef(lcp1Src), ct);
        await File.WriteAllBytesAsync(localCorruptCatalog.GetContentPath(importedOne.Entry), Encoding.UTF8.GetBytes("tampered"), ct);
        string failedZipTarget = Path.Combine(localCorruptDir, "out", "should-not-exist.zip");
        await c.ThrowsExactAsync<ProfilePackageException>(
            "目录本地内容损坏时导出前摘要复核失败",
            () => ProfileBackupPackage.ExportAsync(localCorruptCatalog, failedZipTarget, ct));
        c.True("复核失败不产生半成品备份 zip", !File.Exists(failedZipTarget));
        CheckNoTempLeftovers(c, "本地内容损坏导出失败后无临时残留", Path.Combine(localCorruptDir, "out"));
    }

    private static async Task CheckPackageTamperAndZipSlipRejectionAsync(
        Checks c,
        string baseDir,
        CancellationToken ct)
    {
        c.Section("RD-M1 备份包内容篡改、DCP 语义复核与恶意路径拒绝（Zip Slip）");
        string dir = Path.Combine(baseDir, "package-tamper");
        string sourceCatalogDir = Path.Combine(dir, "source-catalog");
        var sourceCatalog = new ProfileCatalog(sourceCatalogDir);
        string s1 = await WriteSourceAsync(Path.Combine(dir, "s1", "good1.lcp"), Encoding.UTF8.GetBytes("package-item-one"), ct);
        string s2 = await WriteSourceAsync(Path.Combine(dir, "s2", "good2.lcp"), Encoding.UTF8.GetBytes("package-item-two"), ct);
        await sourceCatalog.ImportAsync(new LocalFileRef(s1), ct);
        await sourceCatalog.ImportAsync(new LocalFileRef(s2), ct);

        string validZipPath = Path.Combine(dir, "valid.zip");
        await ProfileBackupPackage.ExportAsync(sourceCatalog, validZipPath, ct);
        byte[] validZip = await File.ReadAllBytesAsync(validZipPath, ct);
        var baseEntries = ReadZipAsList(validZip);
        byte[] manifestBytes = baseEntries.First(p => p.Key == ProfileBackupPackage.ManifestEntryName).Value;

        string targetRoot = Path.Combine(dir, "target-catalog");
        var targetCatalog = new ProfileCatalog(targetRoot);
        string baselineSrc = await WriteSourceAsync(Path.Combine(dir, "baseline", "baseline.lcp"), Encoding.UTF8.GetBytes("baseline"), ct);
        await targetCatalog.ImportAsync(new LocalFileRef(baselineSrc), ct);
        var baselineEntries = await targetCatalog.GetEntriesAsync(ct);
        string outsideCanary = Path.Combine(dir, "outside-should-not-exist.lcp");

        int caseIndex = 0;
        async Task ExpectRejectedAsync(string label, byte[] zipBytes, ProfileCatalog? target = null)
        {
            string caseDir = Path.Combine(dir, $"case-{caseIndex++}");
            Directory.CreateDirectory(caseDir);
            string caseZip = Path.Combine(caseDir, "input.zip");
            await File.WriteAllBytesAsync(caseZip, zipBytes, ct);
            var t = target ?? targetCatalog;
            await c.ThrowsExactAsync<ProfilePackageException>(label, () =>
                ProfileBackupPackage.ImportAsync(t, caseZip, ct));
        }

        await ExpectRejectedAsync("Zip 条目 ../ 越界路径拒绝",
            CreateZip(baseEntries.Append(new KeyValuePair<string, byte[]>("../outside-should-not-exist.lcp", Encoding.UTF8.GetBytes("evil")))));
        c.True("Zip Slip 未写出到目录外", !File.Exists(outsideCanary));

        await ExpectRejectedAsync("Zip 条目子目录路径拒绝",
            CreateZip(baseEntries.Append(new KeyValuePair<string, byte[]>("sub/evil.lcp", Encoding.UTF8.GetBytes("evil")))));
        await ExpectRejectedAsync("Zip 条目绝对路径拒绝",
            CreateZip(baseEntries.Append(new KeyValuePair<string, byte[]>("/abs/evil.lcp", Encoding.UTF8.GetBytes("evil")))));
        await ExpectRejectedAsync("Zip 条目反斜杠路径拒绝",
            CreateZip(baseEntries.Append(new KeyValuePair<string, byte[]>("a\\evil.lcp", Encoding.UTF8.GetBytes("evil")))));
        await ExpectRejectedAsync("Zip 条目盘符路径拒绝",
            CreateZip(baseEntries.Append(new KeyValuePair<string, byte[]>("C:\\evil.lcp", Encoding.UTF8.GetBytes("evil")))));
        await ExpectRejectedAsync("Zip 重复条目名拒绝", BuildZipWithDuplicates(baseEntries, manifestBytes));

        await ExpectRejectedAsync("非 Zip 字节拒绝", Encoding.UTF8.GetBytes("not a zip archive"));

        var tamperedContent = new List<KeyValuePair<string, byte[]>>(baseEntries);
        var sourceEntries = await sourceCatalog.GetEntriesAsync(ct);
        string secondBlobName = sourceEntries.First(e => e.Alias == "good2.lcp").FileName;
        int blobIndex = tamperedContent.FindIndex(p => p.Key == secondBlobName);
        byte[] tamperedBlob = (byte[])tamperedContent[blobIndex].Value.Clone();
        tamperedBlob[0] ^= 0xFF;
        tamperedContent[blobIndex] = new KeyValuePair<string, byte[]>(secondBlobName, tamperedBlob);
        await ExpectRejectedAsync("备份内容字节被篡改时摘要复核拒绝", CreateZip(tamperedContent));

        string forgedDigest = new('B', 32);
        string forgedFileName = forgedDigest + ".lcp";
        var jsonNode = JsonNode.Parse(manifestBytes)!;
        var firstManifestItem = jsonNode["entries"]!.AsArray()[0]!;
        firstManifestItem["digest"] = forgedDigest;
        firstManifestItem["fileName"] = forgedFileName;
        firstManifestItem["contentFile"] = forgedFileName;
        byte[] forgedManifestBytes = Encoding.UTF8.GetBytes(jsonNode.ToJsonString());
        string originalFirstBlobName = baseEntries.First(p => p.Key.EndsWith(".lcp")).Key;
        var forgedEntries = baseEntries
            .Where(p => p.Key != originalFirstBlobName)
            .Select(p => p.Key == ProfileBackupPackage.ManifestEntryName
                ? new KeyValuePair<string, byte[]>(p.Key, forgedManifestBytes)
                : p)
            .Append(new KeyValuePair<string, byte[]>(forgedFileName, Encoding.UTF8.GetBytes("abc")))
            .ToList();
        await ExpectRejectedAsync("manifest digest 与内容 MD5 不一致拒绝", CreateZip(forgedEntries));

        byte[] MutateManifest(Func<JsonNode, JsonNode> mutate)
        {
            var node = JsonNode.Parse(manifestBytes)!;
            var mutated = mutate(node);
            byte[] bytes = Encoding.UTF8.GetBytes(mutated.ToJsonString());
            return CreateZip(baseEntries.Select(p => p.Key == ProfileBackupPackage.ManifestEntryName
                ? new KeyValuePair<string, byte[]>(p.Key, bytes)
                : p));
        }

        await ExpectRejectedAsync("manifest alias 路径越界拒绝",
            MutateManifest(node =>
            {
                node["entries"]![0]!["alias"] = "../evil.lcp";
                return node;
            }));
        await ExpectRejectedAsync("manifest contentFile 路径越界拒绝",
            MutateManifest(node =>
            {
                node["entries"]![0]!["contentFile"] = "../evil.lcp";
                return node;
            }));
        await ExpectRejectedAsync("manifest 未知 schemaVersion 拒绝",
            MutateManifest(node =>
            {
                node["schemaVersion"] = 99;
                return node;
            }));
        await ExpectRejectedAsync("伪造外部 packageKind（如虚构授权）拒绝",
            MutateManifest(node =>
            {
                node["packageKind"] = "adobe-authorized-licensed-bundle";
                return node;
            }));
        await ExpectRejectedAsync("LCP manifest 携带非空 cameraProfileDigest 拒绝",
            MutateManifest(node =>
            {
                node["entries"]![0]!["cameraProfileDigest"] = AbcMd5;
                return node;
            }));
        await ExpectRejectedAsync("manifest 引用缺失内容文件拒绝",
            CreateZip(baseEntries.Where(p => p.Key != secondBlobName)));
        await ExpectRejectedAsync("备份包含 manifest 未引用的额外内容条目拒绝",
            CreateZip(baseEntries.Append(new KeyValuePair<string, byte[]>(new string('C', 32) + ".lcp", Encoding.UTF8.GetBytes("extra")))));

        var afterEntries = await targetCatalog.GetEntriesAsync(ct);
        c.True("全部恶意/篡改包拒绝后目标目录索引零变更", afterEntries.SequenceEqual(baselineEntries));
        c.True("全部恶意/篡改包拒绝后目标目录 blob 数零新增",
            Directory.GetFiles(targetRoot, "*.lcp").Length == baselineEntries.Count);
        c.True("导入失败后无残留 staging 目录",
            Directory.GetDirectories(targetRoot, ".pkg-stage-*").Length == 0);
        c.NoTempArtifacts("导入失败后目标目录无 .tmp/.bak 残留", targetRoot);

        // 含 DCP 包的语义指纹重算核对（内容 MD5 完全正确，仅元数据或语义指纹不一致也必须零变更拒绝）
        var dcpSource = new ProfileCatalog(Path.Combine(dir, "dcp-source"), new RecordingDcpFingerprint(content =>
            StandardDcpFingerprint("Package DCP Name", "ILCE-1", content)));
        string dcpSrc = await WriteSourceAsync(Path.Combine(dir, "dcp-src", "PkgCam.dcp"), Encoding.UTF8.GetBytes("pkg-dcp-payload"), ct);
        await dcpSource.ImportAsync(new LocalFileRef(dcpSrc), ct);
        string dcpZipPath = Path.Combine(dir, "dcp-package.zip");
        await ProfileBackupPackage.ExportAsync(dcpSource, dcpZipPath, ct);
        var dcpZipEntries = ReadZipAsList(await File.ReadAllBytesAsync(dcpZipPath, ct));
        byte[] dcpManifest = dcpZipEntries.First(p => p.Key == ProfileBackupPackage.ManifestEntryName).Value;

        byte[] MutateDcpManifest(string field, object? value)
        {
            var node = JsonNode.Parse(dcpManifest)!;
            node["entries"]![0]![field] = value is null ? null : JsonValue.Create(value);
            byte[] bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
            return CreateZip(dcpZipEntries.Select(p => p.Key == ProfileBackupPackage.ManifestEntryName
                ? new KeyValuePair<string, byte[]>(p.Key, bytes)
                : p));
        }

        var cleanDcpTarget = new ProfileCatalog(Path.Combine(dir, "clean-dcp-target"), new RecordingDcpFingerprint(content =>
            StandardDcpFingerprint("Package DCP Name", "ILCE-1", content)));
        var cleanDcpImport = await ProfileBackupPackage.ImportAsync(cleanDcpTarget, dcpZipPath, ct);
        c.Equal("同指纹端口对照组 DCP 包正常导入", 1, cleanDcpImport.AddedCount);
        c.Equal("对照组 DCP 包保留 cameraProfileDigest", Md5WithPrefix("full:", Encoding.UTF8.GetBytes("pkg-dcp-payload")),
            (await cleanDcpTarget.GetEntriesAsync(ct))[0].CameraProfileDigest);

        var semanticTarget = new ProfileCatalog(Path.Combine(dir, "semantic-target"), new RecordingDcpFingerprint(content =>
            StandardDcpFingerprint("Package DCP Name", "ILCE-1", content)));
        var semanticBaseline = await semanticTarget.GetEntriesAsync(ct);

        await ExpectRejectedAsync("DCP 包 Name 被篡改（内容 MD5 不变）拒绝",
            MutateDcpManifest("name", "Forged Different Name"), semanticTarget);
        await ExpectRejectedAsync("DCP 包 UniqueCameraModel 被篡改拒绝",
            MutateDcpManifest("uniqueCameraModel", "OTHER-MODEL"), semanticTarget);
        await ExpectRejectedAsync("DCP 包 CameraProfileDigest 被篡改拒绝",
            MutateDcpManifest("cameraProfileDigest", AbcMd5), semanticTarget);
        await ExpectRejectedAsync("DCP 包 RenderDataFingerprint 被篡改拒绝",
            MutateDcpManifest("renderDataFingerprint", AbcMd5), semanticTarget);
        await ExpectRejectedAsync("DCP 包 RenderDataFingerprint 非 MD5 格式拒绝",
            MutateDcpManifest("renderDataFingerprint", "render-digest-sample"), semanticTarget);

        var differentPortTarget = new ProfileCatalog(Path.Combine(dir, "different-port-target"), new RecordingDcpFingerprint(content =>
            StandardDcpFingerprint("Package DCP Name", "ILCE-1", content) with { Render = Md5WithPrefix("other-render", content.Span) }));
        await ExpectRejectedAsync("目标目录指纹端口算出不同 Render 时导入拒绝",
            CreateZip(dcpZipEntries), differentPortTarget);

        var afterSemantic = await semanticTarget.GetEntriesAsync(ct);
        c.True("DCP 语义复核失败包全部被拒且目标目录零变更", afterSemantic.SequenceEqual(semanticBaseline)
            && (!Directory.Exists(semanticTarget.RootDirectory)
                || Directory.GetFiles(semanticTarget.RootDirectory, "*.dcp").Length == 0));
        c.True("DCP 语义复核失败后无残留 staging 目录",
            !Directory.Exists(semanticTarget.RootDirectory)
            || Directory.GetDirectories(semanticTarget.RootDirectory, ".pkg-stage-*").Length == 0);
        CheckNoTempLeftovers(c, "DCP 语义复核失败后目标目录无临时残留", semanticTarget.RootDirectory);
    }

    private static async Task CheckPackageLimitsAsync(
        Checks c,
        string baseDir,
        CancellationToken ct)
    {
        c.Section("RD-M1 备份 manifest 与 DCP 内存读取上限");
        string dir = Path.Combine(baseDir, "limits");
        string targetRoot = Path.Combine(dir, "target");
        var target = new ProfileCatalog(targetRoot);
        byte[] baseline = Encoding.UTF8.GetBytes("limits-baseline");
        string baselineSrc = await WriteSourceAsync(Path.Combine(dir, "baseline.lcp"), baseline, ct);
        await target.ImportAsync(new LocalFileRef(baselineSrc), ct);
        var baselineEntries = await target.GetEntriesAsync(ct);

        async Task ExpectPackageRejectedAsync(string label, byte[] zipBytes, ProfileCatalog? targetCatalog = null)
        {
            string caseDir = Path.Combine(dir, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(caseDir);
            string zipPath = Path.Combine(caseDir, "pkg.zip");
            await File.WriteAllBytesAsync(zipPath, zipBytes, ct);
            await c.ThrowsExactAsync<ProfilePackageException>(label, () =>
                ProfileBackupPackage.ImportAsync(targetCatalog ?? target, zipPath, ct));
        }

        // 1) manifest 超过 1 MiB（压缩后很小，验证解压后大小与流读取上限）
        string bigName = new('x', ProfileBackupPackage.MaxManifestBytes + 4096);
        string oversizedManifestJson = "{\"schemaVersion\":1,\"packageKind\":\"" + ProfileBackupPackage.PackageKind
            + "\",\"entries\":[{\"kind\":\"lcp\",\"name\":\"" + bigName + "\",\"digest\":\"" + AbcMd5
            + "\",\"fileName\":\"" + AbcMd5 + ".lcp\",\"contentFile\":\"" + AbcMd5 + ".lcp\",\"alias\":\"a.lcp\",\"uniqueCameraModel\":null}]}";
        c.True("构造的超大 manifest 确实超过 1 MiB", Encoding.UTF8.GetByteCount(oversizedManifestJson) > ProfileBackupPackage.MaxManifestBytes);
        await ExpectPackageRejectedAsync("manifest 超过 1 MiB 明确拒绝",
            CreateZip(new[] { new KeyValuePair<string, byte[]>(ProfileBackupPackage.ManifestEntryName, Encoding.UTF8.GetBytes(oversizedManifestJson)) }));

        // 2) manifest 条目数超过 MaxManifestEntries，但字节数仍在 1 MiB 内
        string minimalEntry = "{\"kind\":\"lcp\",\"name\":\"n\",\"digest\":\"" + AbcMd5
            + "\",\"fileName\":\"" + AbcMd5 + ".lcp\",\"contentFile\":\"" + AbcMd5
            + ".lcp\",\"alias\":\"a.lcp\",\"uniqueCameraModel\":null,\"cameraProfileDigest\":null,\"renderDataFingerprint\":null}";
        string manyEntriesJson = "{\"schemaVersion\":1,\"packageKind\":\"" + ProfileBackupPackage.PackageKind
            + "\",\"entries\":[" + string.Join(",", Enumerable.Repeat(minimalEntry, ProfileBackupPackage.MaxManifestEntries + 1)) + "]}";
        byte[] manyEntriesBytes = Encoding.UTF8.GetBytes(manyEntriesJson);
        c.True("超条目数 manifest 字节数仍小于 1 MiB（独立触发条目数上限）", manyEntriesBytes.Length < ProfileBackupPackage.MaxManifestBytes);
        await ExpectPackageRejectedAsync($"manifest 条目数超过 {ProfileBackupPackage.MaxManifestEntries} 明确拒绝",
            CreateZip(new[] { new KeyValuePair<string, byte[]>(ProfileBackupPackage.ManifestEntryName, manyEntriesBytes) }));

        // 3) 直接导入超过 64 MiB 的 DCP 在指纹 Compute 前即被拒绝
        string oversizedDcpPath = Path.Combine(dir, "oversized.dcp");
        await using (var fs = new FileStream(oversizedDcpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(ProfileCatalog.MaxDcpContentBytes + 1L);
            fs.Position = ProfileCatalog.MaxDcpContentBytes;
            fs.WriteByte(0x42);
        }

        var oversizedFake = new RecordingDcpFingerprint(content => StandardDcpFingerprint("Oversized", "U", content));
        var oversizedCatalog = new ProfileCatalog(Path.Combine(dir, "oversized-catalog"), oversizedFake);
        await c.ThrowsExactAsync<ProfileCatalogException>(
            "超过 64 MiB 的 DCP 导入显式拒绝",
            () => oversizedCatalog.ImportAsync(new LocalFileRef(oversizedDcpPath), ct));
        c.Equal("超限 DCP 在调用指纹端口前即拒绝", 0, oversizedFake.CallCount);
        c.True("超限 DCP 失败不生成索引", !File.Exists(oversizedCatalog.IndexPath));
        CheckNoTempLeftovers(c, "超限 DCP 失败无 .tmp 残留", oversizedCatalog.RootDirectory);

        // 4) 备份包内 DCP 解压长度超过 64 MiB 在 staging 前被拒绝（构造全零数据压缩体积极小）
        string dcpPlaceholderDigest = new('D', 32);
        string dcpContentName = dcpPlaceholderDigest + ".dcp";
        string dcpManifestJson = "{\"schemaVersion\":1,\"packageKind\":\"" + ProfileBackupPackage.PackageKind
            + "\",\"entries\":[{\"kind\":\"dcp\",\"name\":\"big\",\"digest\":\"" + dcpPlaceholderDigest
            + "\",\"fileName\":\"" + dcpContentName + "\",\"contentFile\":\"" + dcpContentName
            + "\",\"alias\":\"big.dcp\",\"uniqueCameraModel\":\"U\",\"cameraProfileDigest\":\"" + AbcMd5
            + "\",\"renderDataFingerprint\":\"" + AbcMd5 + "\"}]}";
        byte[] oversizedDcpZip;
        using (var memory = new MemoryStream())
        {
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var ms = archive.CreateEntry(ProfileBackupPackage.ManifestEntryName).Open())
                {
                    var mb = Encoding.UTF8.GetBytes(dcpManifestJson);
                    ms.Write(mb);
                }

                using var entryStream = archive.CreateEntry(dcpContentName).Open();
                byte[] zeros = new byte[1024 * 1024];
                for (int i = 0; i < 64; i++) entryStream.Write(zeros);
                entryStream.WriteByte(1);
            }

            oversizedDcpZip = memory.ToArray();
        }

        var oversizedTarget = new ProfileCatalog(Path.Combine(dir, "oversized-pkg-target"),
            new RecordingDcpFingerprint(content => StandardDcpFingerprint("U", "U", content)));
        await ExpectPackageRejectedAsync("备份包内超过 64 MiB 的 DCP 条目拒绝",
            oversizedDcpZip, oversizedTarget);
        c.True("包内超限 DCP 拒绝后目录无索引与 blob",
            !File.Exists(oversizedTarget.IndexPath) && (!Directory.Exists(oversizedTarget.RootDirectory)
                || Directory.GetFiles(oversizedTarget.RootDirectory, "*.dcp").Length == 0));
        c.True("包内超限 DCP 拒绝后无 staging 残留",
            !Directory.Exists(oversizedTarget.RootDirectory)
            || Directory.GetDirectories(oversizedTarget.RootDirectory, ".pkg-stage-*").Length == 0);

        c.True("全部上限测试后原目录索引零变更", (await target.GetEntriesAsync(ct)).SequenceEqual(baselineEntries));
    }

    private static string Md5WithPrefix(string prefix, ReadOnlySpan<byte> content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        hash.AppendData(Encoding.UTF8.GetBytes(prefix));
        hash.AppendData(content);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static DcpProfileFingerprint StandardDcpFingerprint(string? name, string? uniqueCameraModel, ReadOnlyMemory<byte> content)
        => new(name, Md5WithPrefix("full:", content.Span), Md5WithPrefix("render:", content.Span), uniqueCameraModel);

    private static void CheckNoTempLeftovers(Checks c, string item, string directory)
    {
        if (!Directory.Exists(directory))
        {
            c.Pass(item);
            return;
        }

        c.NoTempArtifacts(item, directory);
    }

    private static string GetEntryFileName(IReadOnlyList<ProfileCatalogEntry> entries, byte[] content)
    {
        string digest = LcpProfileDigest.ComputeBytes(content);
        return entries.First(e => e.Digest == digest).FileName;
    }

    private static async Task<string> WriteSourceAsync(string path, byte[] content, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content, ct);
        return path;
    }

    private static async Task<byte[]> ReadZipEntryBytesAsync(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        return memory.ToArray();
    }

    private static List<KeyValuePair<string, byte[]>> ReadZipAsList(byte[] zipBytes)
    {
        using var archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var result = new List<KeyValuePair<string, byte[]>>();
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            result.Add(new KeyValuePair<string, byte[]>(entry.FullName, memory.ToArray()));
        }

        return result;
    }

    private static byte[] CreateZip(IEnumerable<KeyValuePair<string, byte[]>> entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var pair in entries)
            {
                var entry = archive.CreateEntry(pair.Key);
                using var stream = entry.Open();
                stream.Write(pair.Value);
            }
        }

        return memory.ToArray();
    }

    private static byte[] BuildZipWithDuplicates(List<KeyValuePair<string, byte[]>> entries, byte[] manifestBytes)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var pair in entries)
            {
                var entry = archive.CreateEntry(pair.Key);
                using var stream = entry.Open();
                stream.Write(pair.Value);
            }

            var duplicate = archive.CreateEntry(ProfileBackupPackage.ManifestEntryName);
            using var dupStream = duplicate.Open();
            dupStream.Write(manifestBytes);
        }

        return memory.ToArray();
    }

    private sealed class RecordingDcpFingerprint(Func<ReadOnlyMemory<byte>, DcpProfileFingerprint> handler)
        : IDcpProfileFingerprint
    {
        private readonly Func<ReadOnlyMemory<byte>, DcpProfileFingerprint> _handler = handler;

        public int CallCount { get; private set; }

        public List<byte[]> Received { get; } = new();

        public DcpProfileFingerprint Compute(ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            Received.Add(content.ToArray());
            return _handler(content);
        }
    }

    private sealed class TestFileRef(string name, Func<CancellationToken, Task<Stream>> opener) : IFileRef
    {
        private readonly Func<CancellationToken, Task<Stream>> _opener = opener;

        public string Name => name;

        public Uri Path => new("https://example.invalid/" + name);

        public StorageItemId StorageId => StorageItemId.FromProvider("test", Guid.NewGuid().ToString("N"));

        public string? TryGetLocalPath() => null;

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => _opener(cancellationToken);

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new StorageItemBasicProperties(null, null));

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(null);
    }

    private sealed class NonSeekableReadStream(Stream inner) : Stream
    {
        private readonly Stream _inner = inner;

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
