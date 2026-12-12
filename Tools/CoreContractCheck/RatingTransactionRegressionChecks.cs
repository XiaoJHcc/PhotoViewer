using System.Text;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 评分写入事务的回归项：预检写权限探测、同值 NoChange 的复核、写入后来源集合重发现、
/// 多份内嵌 XMP 中 Rated 与 Missing 的冲突判定、Unreadable 状态与只读来源整组零修改，
/// 以及网络盘在关闭写句柄时推进 mtime 后的连续评分收敛。
/// </summary>
internal static class RatingTransactionRegressionChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        await CheckReadOnlySidecarAsync(c, root);
        await CheckNoChangeExternalChangeAsync(c, root);
        await CheckNoChangeSameValueRewriteAsync(c, root);
        await CheckMultiPacketMissingConflictAsync(c, root);
        await CheckFinalSetAddedAsync(c, root);
        await CheckFinalSetRemovedAsync(c, root);
        await CheckUnreadableStateAsync(c, root);
        await CheckNetworkCloseRevisionAsync(c, root);
    }

    // ---------------------------------------------------------------- 只读来源预检

    private static async Task CheckReadOnlySidecarAsync(Checks c, string root)
    {
        c.Section("预检写权限探测与只读 sidecar 整组零修改");

        var rules = Rules(("jpg", "JPG", ".jpg"));

        // 预检本身必须零写入：字节、长度、mtime 都不能变。
        var probePath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "probe-prepare.jpg");
        var probeBytes = await File.ReadAllBytesAsync(probePath);
        var probeModified = File.GetLastWriteTimeUtc(probePath);
        var probeStore = XmpRatingStoreFactory.Create(new LocalFileRef(probePath));
        var probePreparation = await probeStore.PrepareAsync(3, safeMode: false);
        c.True("同值预检仍标记 NoChange", probePreparation.NoChange);
        c.Bytes("预检写权限探测不改字节", probeBytes, await File.ReadAllBytesAsync(probePath));
        c.Equal("预检写权限探测不改长度", (long)probeBytes.Length, new FileInfo(probePath).Length);
        c.Equal("预检写权限探测不改 mtime", probeModified, File.GetLastWriteTimeUtc(probePath));

        // 值不同：只读 sidecar 必须让整组在首次修改前失败，安全模式关闭也不例外。
        var photoPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "readonly-side.jpg");
        var photoBytes = await File.ReadAllBytesAsync(photoPath);
        var sidecarPath = Path.Combine(root, "readonly-side.xmp");
        var sidecarBytes = Sidecar("5");
        await File.WriteAllBytesAsync(sidecarPath, sidecarBytes);
        SetReadOnly(sidecarPath, readOnly: true);
        try
        {
            var photo = new ImageFile(new LocalFileRef(photoPath));
            var group = PhotoGroupMap.Build([photo], false, rules).GroupFor(photo)!;
            var result = await new RatingService().SetRatingAsync(group, 4, safeMode: false);
            c.Equal("只读 sidecar（安全模式关闭）整组失败", RatingWriteOutcome.RolledBack, result.Outcome);
            c.True("只读 sidecar 不产生物理修改", !result.AnyFileModified);
            c.Bytes("只读 sidecar 失败后照片不变", photoBytes, await File.ReadAllBytesAsync(photoPath));
            c.Bytes("只读 sidecar 失败后 sidecar 不变", sidecarBytes, await File.ReadAllBytesAsync(sidecarPath));
            c.True("只读 sidecar 失败后权限不变",
                OperatingSystem.IsWindows()
                    ? File.GetAttributes(sidecarPath).HasFlag(FileAttributes.ReadOnly)
                    : File.GetUnixFileMode(sidecarPath) == UnixFileMode.UserRead,
                "只读状态被写操作改写了");
            c.True("只读 sidecar 失败原因指明写入前检查",
                result.FailureReason?.Contains("写入前检查", StringComparison.Ordinal) == true);
        }
        finally
        {
            SetReadOnly(sidecarPath, readOnly: false);
        }

        // 值相同：同值 NoChange 也要证明来源可写，不能被“无需写入”冒充成功。
        var samePath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "readonly-same.jpg");
        var sameBytes = await File.ReadAllBytesAsync(samePath);
        var sameSidecarPath = Path.Combine(root, "readonly-same.xmp");
        var sameSidecarBytes = Sidecar("3");
        await File.WriteAllBytesAsync(sameSidecarPath, sameSidecarBytes);
        SetReadOnly(sameSidecarPath, readOnly: true);
        try
        {
            var samePhoto = new ImageFile(new LocalFileRef(samePath));
            var sameGroup = PhotoGroupMap.Build([samePhoto], false, rules).GroupFor(samePhoto)!;
            var sameResult = await new RatingService().SetRatingAsync(sameGroup, 3, safeMode: false);
            c.Equal("只读同值 sidecar 不返回 NoChange", RatingWriteOutcome.RolledBack, sameResult.Outcome);
            c.True("只读同值 sidecar 不声称成功", !sameResult.IsApplied);
            c.True("只读同值 sidecar 没有物理修改", !sameResult.AnyFileModified);
            c.Bytes("只读同值失败后照片不变", sameBytes, await File.ReadAllBytesAsync(samePath));
            c.Bytes("只读同值失败后 sidecar 不变", sameSidecarBytes, await File.ReadAllBytesAsync(sameSidecarPath));
        }
        finally
        {
            SetReadOnly(sameSidecarPath, readOnly: false);
        }
    }

    // ---------------------------------------------------------------- 同值中途外改

    private static async Task CheckNoChangeExternalChangeAsync(Checks c, string root)
    {
        c.Section("同值 NoChange 期间外部改值不得成功");

        var rules = Rules(("jpg", "JPG", ".jpg"));
        var photoPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "nochange-ext.jpg");
        var photoBytes = await File.ReadAllBytesAsync(photoPath);
        var sidecarPath = Path.Combine(root, "nochange-ext.xmp");
        await File.WriteAllBytesAsync(sidecarPath, Sidecar("3"));

        var photo = new ImageFile(new LocalFileRef(photoPath));
        var group = PhotoGroupMap.Build([photo], false, rules).GroupFor(photo)!;

        // sidecar 预检返回 NoChange 之后，绕过事务直接改写磁盘为 5。
        var service = new RatingService(
            XmpRatingStoreFactory.Create,
            file => new HookedStore(
                XmpRatingStoreFactory.CreateSidecar(file),
                afterPrepare: () => File.WriteAllBytesAsync(sidecarPath, Sidecar("5"))));

        var result = await service.SetRatingAsync(group, 3, safeMode: true);
        c.Equal("同值中途外改不得返回 NoChange", RatingWriteOutcome.RolledBack, result.Outcome);
        c.True("同值中途外改不声称成功", !result.IsApplied);
        c.True("同值中途外改没有物理修改", !result.AnyFileModified);
        c.Bytes("同值中途外改保留照片字节", photoBytes, await File.ReadAllBytesAsync(photoPath));
        c.Equal("同值中途外改保留外部写入值", 5,
            (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarPath))).NumericValue);
    }

    private static async Task CheckNoChangeSameValueRewriteAsync(Checks c, string root)
    {
        c.Section("同值 NoChange 期间来源被同值改写也不得成功");

        var rules = Rules(("jpg", "JPG", ".jpg"));
        var photoPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "nochange-rewrite.jpg");
        var sidecarPath = Path.Combine(root, "nochange-rewrite.xmp");
        await File.WriteAllBytesAsync(sidecarPath, Sidecar("3"));

        // 值仍是 3，但整个包被外部重写（这里加了 dc:title）：revision 变化必须被发现。
        var rewritten = Packet(
            "<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"3\">"
            + "<dc:title xmlns:dc=\"http://purl.org/dc/elements/1.1/\">外部重写</dc:title></rdf:Description>");

        var photo = new ImageFile(new LocalFileRef(photoPath));
        var group = PhotoGroupMap.Build([photo], false, rules).GroupFor(photo)!;
        var service = new RatingService(
            XmpRatingStoreFactory.Create,
            file => new HookedStore(
                XmpRatingStoreFactory.CreateSidecar(file),
                afterPrepare: () => File.WriteAllBytesAsync(sidecarPath, rewritten)));

        var result = await service.SetRatingAsync(group, 3, safeMode: true);
        c.Equal("同值改写不得返回 NoChange", RatingWriteOutcome.RolledBack, result.Outcome);
        c.True("同值改写没有物理修改", !result.AnyFileModified);
        c.Bytes("同值改写保留外部字节", rewritten, await File.ReadAllBytesAsync(sidecarPath));
        c.Equal("同值改写后外部值仍为 3", 3,
            (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarPath))).NumericValue);
    }

    // ---------------------------------------------------------------- 多份内嵌 XMP

    private static async Task CheckMultiPacketMissingConflictAsync(Checks c, string root)
    {
        c.Section("多份内嵌 XMP：一包 Rated 一包 Missing 判冲突");

        var fixturePath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "multi-missing-src.jpg");
        var fixture = await File.ReadAllBytesAsync(fixturePath);
        var (offset, length) = FindCanonicalXmpSegment(fixture);
        var ratedSegment = fixture.AsSpan(offset, length).ToArray();
        var missingSegment = BuildCanonicalApp1(Packet(
            "<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\">"
            + "<dc:title xmlns:dc=\"http://purl.org/dc/elements/1.1/\">缺 Rating 的包</dc:title></rdf:Description>",
            padding: 512));

        var combined = new byte[fixture.Length - length + ratedSegment.Length + missingSegment.Length];
        fixture.AsSpan(0, offset).CopyTo(combined);
        ratedSegment.CopyTo(combined.AsSpan(offset));
        missingSegment.CopyTo(combined.AsSpan(offset + ratedSegment.Length));
        fixture.AsSpan(offset + length).CopyTo(combined.AsSpan(offset + ratedSegment.Length + missingSegment.Length));

        var path = Path.Combine(root, "multi-missing.jpg");
        await File.WriteAllBytesAsync(path, combined);
        var file = new LocalFileRef(path);

        var probe = await XmpRatingReader.ProbeEmbeddedAsync(file);
        c.Equal("两份 canonical XMP 都被枚举", 2, probe.XmpDirectoryCount);

        var embedded = await XmpRatingReader.ReadEmbeddedAsync(file);
        c.Equal("一包 Rated 一包 Missing 判 Conflict", XmpRatingState.Conflict, embedded.State);
        c.Equal("冲突不挑一个值冒充一致", null, embedded.ValueOrNull);

        var exif = await ExifLoader.LoadExifDataAsync(file);
        c.True("完整 EXIF 读取保留冲突状态",
            exif is { RatingState: XmpRatingState.Conflict } && exif.Rating is null);

        var image = new ImageFile(file);
        image.ApplyRatingSources(exif!.RatingSources);
        var group = PhotoGroupMap.Build([image], false, Rules(("jpg", "JPG", ".jpg"))).GroupFor(image)!;
        c.True("Rated+Missing 多包组视为星级冲突", group.HasRatingConflict);

        var write = await new RatingService().SetRatingAsync(group, 4, safeMode: true);
        c.Equal("多份 XMP 冲突时写入预检失败", RatingWriteOutcome.RolledBack, write.Outcome);
        c.Bytes("多份 XMP 冲突预检零修改", combined, await File.ReadAllBytesAsync(path));
    }

    // ---------------------------------------------------------------- 最终来源集合

    private static async Task CheckFinalSetAddedAsync(Checks c, string root)
    {
        c.Section("写入后新增 sidecar 不得算成功（写后回滚）");

        var rules = Rules(("jpg", "JPG", ".jpg"));
        var photoPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "added-source.jpg");
        var photoBytes = await File.ReadAllBytesAsync(photoPath);
        var sidecarPath = Path.Combine(root, "added-source.xmp");
        if (File.Exists(sidecarPath)) File.Delete(sidecarPath);

        var photo = new ImageFile(new LocalFileRef(photoPath));
        var group = PhotoGroupMap.Build([photo], false, rules).GroupFor(photo)!;

        // 内嵌来源预检通过后、提交之前，另一个程序新建了同名 sidecar。
        var service = new RatingService(
            file => new HookedStore(
                XmpRatingStoreFactory.Create(file),
                afterPrepare: () => File.WriteAllBytesAsync(sidecarPath, Sidecar("5"))),
            XmpRatingStoreFactory.CreateSidecar);

        var result = await service.SetRatingAsync(group, 4, safeMode: true);
        c.Equal("预检后新增 sidecar 不得 Applied", RatingWriteOutcome.RolledBack, result.Outcome);
        c.True("新增 sidecar 后已写来源被补偿", result.Files
            .SelectMany(file => file.Sources)
            .Any(source => source.Written && source.CompensationError == null));
        c.Bytes("新增 sidecar 后照片恢复原字节", photoBytes, await File.ReadAllBytesAsync(photoPath));
        c.Equal("新增 sidecar 未被本次写入", 5,
            (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarPath))).NumericValue);
        c.True("新增 sidecar 失败原因说明来源集合变化",
            result.FailureReason?.Contains("新增", StringComparison.Ordinal) == true);
    }

    private static async Task CheckFinalSetRemovedAsync(Checks c, string root)
    {
        c.Section("写入后 sidecar 消失不得算成功");

        var rules = Rules(("jpg", "JPG", ".jpg"));
        var photoPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "removed-source.jpg");
        var photoBytes = await File.ReadAllBytesAsync(photoPath);
        var sidecarPath = Path.Combine(root, "removed-source.xmp");
        await File.WriteAllBytesAsync(sidecarPath, Sidecar("3"));

        var photo = new ImageFile(new LocalFileRef(photoPath));
        var group = PhotoGroupMap.Build([photo], false, rules).GroupFor(photo)!;

        // sidecar 预检返回 NoChange 之后被外部删除；全组本应 NoChange，但来源已消失。
        var service = new RatingService(
            XmpRatingStoreFactory.Create,
            file => new HookedStore(
                XmpRatingStoreFactory.CreateSidecar(file),
                afterPrepare: () =>
                {
                    File.Delete(sidecarPath);
                    return Task.CompletedTask;
                }));

        var result = await service.SetRatingAsync(group, 3, safeMode: true);
        c.Equal("预检后 sidecar 消失不得 NoChange", RatingWriteOutcome.RolledBack, result.Outcome);
        c.True("sidecar 消失不声称成功", !result.IsApplied);
        c.True("sidecar 消失不产生物理修改", !result.AnyFileModified);
        c.Bytes("sidecar 消失后照片不变", photoBytes, await File.ReadAllBytesAsync(photoPath));
        c.True("sidecar 仍未重新创建", !File.Exists(sidecarPath));
        c.True("sidecar 消失失败原因说明来源消失",
            result.FailureReason?.Contains("消失", StringComparison.Ordinal) == true);
    }

    // ---------------------------------------------------------------- Unreadable

    private static async Task CheckUnreadableStateAsync(Checks c, string root)
    {
        c.Section("Unreadable 与 Invalid 的语义区分");

        var rules = Rules(("jpg", "JPG", ".jpg"));
        var photoPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "unreadable.jpg");
        var sidecarPath = Path.Combine(root, "unreadable.xmp");
        await File.WriteAllBytesAsync(sidecarPath, Sidecar("3"));

        if (OperatingSystem.IsWindows())
        {
            // Windows 没有 POSIX 的 0000 模式：用独占句柄让读取方拿到共享冲突，语义同为"读不进来"。
            using var exclusive = new FileStream(sidecarPath, FileMode.Open, FileAccess.Read, FileShare.None);
            await CheckUnreadableSourcesAsync(c, rules, photoPath, sidecarPath, root);
        }
        else
        {
            File.SetUnixFileMode(sidecarPath, UnixFileMode.None);
            try
            {
                await CheckUnreadableSourcesAsync(c, rules, photoPath, sidecarPath, root);
            }
            finally
            {
                File.SetUnixFileMode(sidecarPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        // 内容损坏仍按 Invalid：包读得到、但语义不可用，与“读不进来”分开。
        var corruptPath = Path.Combine(root, "corrupt-state.xmp");
        await File.WriteAllBytesAsync(corruptPath, Encoding.UTF8.GetBytes("<x:xmpmeta><rdf:RDF>"));
        var corrupt = await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(corruptPath));
        c.Equal("损坏包仍是 Invalid", XmpRatingState.Invalid, corrupt.State);

        var outOfRangePath = Path.Combine(root, "out-of-range.xmp");
        await File.WriteAllBytesAsync(outOfRangePath, Sidecar("9"));
        var outOfRange = await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(outOfRangePath));
        c.Equal("可解析的越界值是 Invalid", XmpRatingState.Invalid, outOfRange.State);
    }

    /// <summary>Unreadable 来源的语义断言：与"如何让来源读不进来"的平台做法无关。</summary>
    private static async Task CheckUnreadableSourcesAsync(
        Checks c,
        PhotoFormatRule[] rules,
        string photoPath,
        string sidecarPath,
        string root)
    {
        var source = await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarPath));
        c.Equal("读取被拒的 sidecar 是 Unreadable", XmpRatingState.Unreadable, source.State);
        c.True("Unreadable 带明确原因", source.Error != null);
        c.Equal("Unreadable 不提供可比较数值", null, source.Snapshot.ValueOrNull);

        var photo = new ImageFile(new LocalFileRef(photoPath));
        photo.ApplyRatingSources(
        [
            new RatingSourceState(XmpRatingSource.Embedded, photo.File,
                new XmpRatingSnapshot(XmpRatingState.Rated, 3, XmpRatingSource.Embedded)),
            source,
        ]);
        var group = PhotoGroupMap.Build([photo], false, rules).GroupFor(photo)!;
        c.True("可读来源 + Unreadable 来源视为冲突", group.HasRatingConflict);

        var unreadableFile = new ImageFile(new LocalFileRef(Path.Combine(root, "unreadable-only.jpg")));
        unreadableFile.ApplyRatingSources(
        [
            new RatingSourceState(XmpRatingSource.Embedded, unreadableFile.File,
                XmpRatingSnapshot.Unreadable(XmpRatingSource.Embedded, "读取被拒")),
        ]);
        c.Equal("Unreadable 代表状态", XmpRatingState.Unreadable, unreadableFile.RatingState);
        c.Equal("Unreadable 代表数值为 0", 0, unreadableFile.Rating);
        c.True("单个 Unreadable 代表视为冲突",
            PhotoGroupMap.Build([unreadableFile], false, rules).GroupFor(unreadableFile)!.HasRatingConflict);
    }

    // ---------------------------------------------------------------- 网络盘关闭句柄推进 mtime

    /// <summary>
    /// SMB 在最后一个写句柄关闭时提交元数据，客户端拿到的 mtime 会向后跳一大步。预检的写权限探测
    /// 同样是“打开再关闭”一个 ReadWrite 句柄，因此它记录的修订在关闭之后就可能已经过期；
    /// 提交阶段若拿旧修订复核，会把自己刚关闭的句柄造成的时间推进误判成外部修改。
    /// 这里在真实 HEIF + RAW 组上复现该行为：关闭 RW 句柄即把磁盘 mtime 推进 3 秒（超过网络盘 2 秒容差）。
    /// </summary>
    private static async Task CheckNetworkCloseRevisionAsync(Checks c, string root)
    {
        c.Section("网络盘关闭写句柄推进 mtime 后连续评分仍收敛");

        const string stem = "network-close";
        var heifPath = CopyFixture("Fixtures/heif/color-srgb.heic", root, stem + ".HIF");
        var rawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", root, stem + ".ARW");
        var heifStorage = new CloseAdvancingFileRef(heifPath);
        var rawStorage = new CloseAdvancingFileRef(rawPath);

        var heif = new ImageFile(heifStorage);
        var raw = new ImageFile(rawStorage);
        var rules = Rules(("hif", "HEIF", ".hif"), ("arw", "RAW", ".arw"));
        var group = PhotoGroupMap.Build([heif, raw], mergeSameName: true, rules).GroupFor(raw)!;
        c.Equal("同 stem 的 HEIF 与 RAW 组成一个组", 2, group.Files.Count);
        c.Equal("网络盘画像使用 2 秒时间容差", TimeSpan.FromSeconds(2), heifStorage.Profile.RevisionTimeTolerance);

        var service = new RatingService();
        var outcomes = new List<RatingWriteResult>();
        foreach (var rating in new[] { 3, 4, 5 })
            outcomes.Add(await service.SetRatingAsync(group, rating, safeMode: true));

        c.True("模拟的 SMB 确实在关闭 RW 句柄时推进了 mtime",
            heifStorage.CloseAdvanceCount + rawStorage.CloseAdvanceCount > 0,
            "没有观察到关闭后推进，用例未覆盖目标路径");

        for (var index = 0; index < outcomes.Count; index++)
        {
            var result = outcomes[index];
            c.True($"第 {index + 1} 次请求不为 Partial/RolledBack",
                result.Outcome is RatingWriteOutcome.Applied or RatingWriteOutcome.NoChange or RatingWriteOutcome.Superseded,
                $"{result.Outcome}：{result.FailureReason}");
        }

        c.Equal("最后一次请求 Applied", RatingWriteOutcome.Applied, outcomes[^1].Outcome);

        var heifOnDisk = await XmpRatingStoreFactory.Create(new LocalFileRef(heifPath)).ReadAsync();
        var rawOnDisk = await XmpRatingStoreFactory.Create(new LocalFileRef(rawPath)).ReadAsync();
        c.Equal("HEIF 磁盘状态", XmpRatingState.Rated, heifOnDisk.State);
        c.Equal("HEIF 磁盘 Rating", 5, heifOnDisk.Value);
        c.Equal("RAW 磁盘状态", XmpRatingState.Rated, rawOnDisk.State);
        c.Equal("RAW 磁盘 Rating", 5, rawOnDisk.Value);

        // 包装层的属性读数必须来自当前磁盘，而不是句柄打开时的快照。
        var properties = await heifStorage.GetBasicPropertiesAsync();
        c.Equal("关闭句柄后属性读数是磁盘真实 mtime",
            new DateTimeOffset(File.GetLastWriteTimeUtc(heifPath), TimeSpan.Zero), properties.DateModified);
    }

    /// <summary>按平台把文件置为只读/可写：Windows 用属性，其余用 unix 模式。</summary>
    private static void SetReadOnly(string path, bool readOnly)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, readOnly ? FileAttributes.ReadOnly : FileAttributes.Normal);
            return;
        }

        File.SetUnixFileMode(path, readOnly ? UnixFileMode.UserRead : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    // ---------------------------------------------------------------- 测试替身与工具

    /// <summary>在预检/提交返回后插入一次外部动作的存储包装（只用于制造竞态，不改写事务语义）。</summary>
    private sealed class HookedStore : IXmpRatingStore
    {
        private readonly IXmpRatingStore _inner;
        private readonly Func<Task>? _afterPrepare;

        public HookedStore(IXmpRatingStore inner, Func<Task>? afterPrepare = null)
        {
            _inner = inner;
            _afterPrepare = afterPrepare;
        }

        public Task<XmpRatingSnapshot> ReadAsync(CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(cancellationToken);

        public async Task<XmpRatingPreparation> PrepareAsync(
            int rating,
            bool safeMode,
            CancellationToken cancellationToken = default)
        {
            var preparation = await _inner.PrepareAsync(rating, safeMode, cancellationToken).ConfigureAwait(false);
            if (_afterPrepare != null) await _afterPrepare().ConfigureAwait(false);
            return preparation;
        }

        public Task<XmpRatingWriteReceipt> CommitAsync(
            XmpRatingPreparation preparation,
            CancellationToken cancellationToken = default) =>
            _inner.CommitAsync(preparation, cancellationToken);

        public Task RestoreAsync(XmpRatingWriteReceipt receipt, CancellationToken cancellationToken = default) =>
            _inner.RestoreAsync(receipt, cancellationToken);
    }

    /// <summary>
    /// 网络盘引用：读写仍走 <see cref="LocalFileRef"/>，画像换成 <see cref="StorageProfile.NetworkFile"/>，
    /// 并把 ReadWrite 会话的关闭模拟成 SMB 提交元数据——关闭后磁盘 mtime 再推进 3 秒。
    /// 只读会话不推进，读取不影响文件时间戳。
    /// </summary>
    private sealed class CloseAdvancingFileRef : IFileRef
    {
        private readonly LocalFileRef _inner;
        private readonly string _path;

        public CloseAdvancingFileRef(string path)
        {
            _inner = new LocalFileRef(path);
            _path = path;
        }

        public int CloseAdvanceCount { get; private set; }

        public string Name => _inner.Name;

        public Uri Path => _inner.Path;

        public StorageItemId StorageId => _inner.StorageId;

        public StorageCapabilities Capabilities => _inner.Capabilities;

        public StorageProfile Profile => StorageProfile.NetworkFile;

        public string? TryGetLocalPath() => _inner.TryGetLocalPath();

        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() =>
            _inner.TryGetEnumeratedBasicProperties();

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) =>
            _inner.OpenReadAsync(cancellationToken);

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(
            CancellationToken cancellationToken = default) =>
            _inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) =>
            _inner.GetParentAsync(cancellationToken);

        public async Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode,
            CancellationToken cancellationToken = default)
        {
            var session = await _inner.OpenRandomAccessAsync(mode, cancellationToken).ConfigureAwait(false);
            return new CloseAdvancingSession(session, mode, _path, () => CloseAdvanceCount++);
        }

        public Task AtomicWriteAsync(
            Func<Stream, CancellationToken, Task> writeAsync,
            StorageRevision? expectedRevision = null,
            CancellationToken cancellationToken = default) =>
            _inner.AtomicWriteAsync(writeAsync, expectedRevision, cancellationToken);

        public Task DeleteAsync(CancellationToken cancellationToken = default) =>
            _inner.DeleteAsync(cancellationToken);
    }

    /// <summary>关闭 ReadWrite 会话时把磁盘 mtime 推进 3 秒，模拟 SMB 服务端的元数据提交时机。</summary>
    private sealed class CloseAdvancingSession : IStorageRandomAccessSession
    {
        private const int CloseAdvanceSeconds = 3;

        private readonly IStorageRandomAccessSession _inner;
        private readonly StorageAccessMode _mode;
        private readonly string _path;
        private readonly Action _onClosed;

        public CloseAdvancingSession(
            IStorageRandomAccessSession inner,
            StorageAccessMode mode,
            string path,
            Action onClosed)
        {
            _inner = inner;
            _mode = mode;
            _path = path;
            _onClosed = onClosed;
        }

        public long Length => _inner.Length;

        public StorageRevision? Revision => _inner.Revision;

        public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(offset, buffer, cancellationToken);

        public ValueTask WriteAsync(
            long offset,
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(offset, buffer, cancellationToken);

        public ValueTask SetLengthAsync(long length, CancellationToken cancellationToken = default) =>
            _inner.SetLengthAsync(length, cancellationToken);

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) =>
            _inner.FlushAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            if (_mode != StorageAccessMode.ReadWrite) return;

            File.SetLastWriteTimeUtc(_path, File.GetLastWriteTimeUtc(_path).AddSeconds(CloseAdvanceSeconds));
            _onClosed();
        }
    }

    private static (int Offset, int Length) FindCanonicalXmpSegment(byte[] jpeg)
    {
        var index = 2; // 跳过 SOI
        while (index + 4 <= jpeg.Length)
        {
            if (jpeg[index] != 0xFF) break;
            var marker = jpeg[index + 1];
            if (marker == 0xDA) break;
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                index += 2;
                continue;
            }

            var length = (jpeg[index + 2] << 8) | jpeg[index + 3];
            if (length < 2) break;

            var headerStart = index + 4;
            if (marker == 0xE1 &&
                headerStart + 29 <= jpeg.Length &&
                jpeg.AsSpan(headerStart, 29).SequenceEqual("http://ns.adobe.com/xap/1.0/\0"u8))
            {
                return (index, length + 2);
            }

            index += 2 + length;
        }

        throw new InvalidOperationException("JPEG 夹具缺少 canonical XMP APP1");
    }

    private static byte[] BuildCanonicalApp1(byte[] packet)
    {
        var header = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
        var length = 2 + header.Length + packet.Length;
        var segment = new byte[2 + length];
        segment[0] = 0xFF;
        segment[1] = 0xE1;
        segment[2] = (byte)(length >> 8);
        segment[3] = (byte)(length & 0xFF);
        header.CopyTo(segment.AsSpan(4));
        packet.CopyTo(segment.AsSpan(4 + header.Length));
        return segment;
    }

    private static byte[] Packet(string description, int padding = 4096)
    {
        var text = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + description
            + "</rdf:RDF></x:xmpmeta>"
            + new string(' ', padding);
        return Encoding.UTF8.GetBytes(text);
    }

    private static byte[] Sidecar(string rating) =>
        Packet($"<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"{rating}\" />");

    private static PhotoFormatRule[] Rules(params (string Id, string Name, string Extension)[] formats) =>
        formats
            .Select(item => new PhotoFormatRule(item.Id, item.Name, [item.Extension]))
            .ToArray();

    private static string CopyFixture(string relative, string root, string name)
    {
        if (!File.Exists(relative)) throw new FileNotFoundException("缺少验收夹具", relative);
        var path = Path.Combine(root, name);
        File.Copy(relative, path, overwrite: true);
        return path;
    }
}
