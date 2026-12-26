using System.Reactive.Concurrency;
using System.Text;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using PhotoViewer.ViewModels.Main;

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
        await CheckWriteWindowStagesAsync(c, root);
        await CheckFailureWindowStagesAsync(c, root);
        await CheckShutdownAdmissionGateAsync(c, root);
        await CheckRestorationUnverifiedAsync(c, root);
        await CheckControlledConcurrencyAndRevisionAsync(c, root);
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
        c.Equal("预检后新增 sidecar 不得 Applied，来源集合变化归类 Partial", RatingWriteOutcome.Partial, result.Outcome);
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
        c.Equal("预检后 sidecar 消失不得 NoChange，来源集合变化归类 Partial", RatingWriteOutcome.Partial, result.Outcome);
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

    // ---------------------------------------------------------------- 不可取消写盘区间同步点

    private static async Task CheckWriteWindowStagesAsync(Checks c, string root)
    {
        c.Section("不可取消写盘区间覆盖全部提交与写后验证");

        var rules = Rules(("jpg", "JPG", ".jpg"), ("heif", "HEIF", ".hif"));
        var jpgPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "window.jpg");
        var heifPath = CopyFixture("Fixtures/heif/color-srgb.heic", root, "window.hif");
        var jpg = new ImageFile(new LocalFileRef(jpgPath));
        var heif = new ImageFile(new LocalFileRef(heifPath));
        var group = PhotoGroupMap.Build([jpg, heif], true, rules).GroupFor(jpg)!;

        var beforeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var betweenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var betweenRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var service = new RatingService
        {
            BeforeFirstCommitForTest = () =>
            {
                beforeEntered.TrySetResult();
                return beforeRelease.Task;
            },
            BetweenSourceCommitsForTest = () =>
            {
                betweenEntered.TrySetResult();
                return betweenRelease.Task;
            },
            DuringVerifyForTest = () =>
            {
                verifyEntered.TrySetResult();
                return verifyRelease.Task;
            },
        };

        var writeTask = service.SetRatingAsync(group, 4, safeMode: true);
        try
        {
            await beforeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            c.True("首个来源提交前已登记写盘区间", DiskWriteTracker.ActiveCount > 0);
            c.True("首个来源提交前等待空闲不返回",
                !(await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromMilliseconds(50))));
            beforeRelease.TrySetResult();

            await betweenEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            c.True("两个来源提交之间写盘区间不归零", DiskWriteTracker.ActiveCount > 0);
            c.True("两个来源提交之间等待空闲不返回",
                !(await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromMilliseconds(50))));
            betweenRelease.TrySetResult();

            await verifyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            c.True("写后验证期间写盘区间不归零", DiskWriteTracker.ActiveCount > 0);
            c.True("写后验证期间等待空闲不返回",
                !(await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromMilliseconds(50))));
            verifyRelease.TrySetResult();

            var result = await writeTask.WaitAsync(TimeSpan.FromSeconds(10));
            c.Equal("同步点写入成功", RatingWriteOutcome.Applied, result.Outcome);
            c.Equal("写盘区间结束后活跃计数归零", 0, DiskWriteTracker.ActiveCount);
            c.True("写盘区间结束后等待空闲立即成功",
                await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            beforeRelease.TrySetResult();
            betweenRelease.TrySetResult();
            verifyRelease.TrySetResult();
        }
    }

    private static async Task CheckFailureWindowStagesAsync(Checks c, string root)
    {
        c.Section("不可取消写盘区间覆盖逆序补偿与最终真值重读");

        var rules = Rules(("jpg", "JPG", ".jpg"), ("heif", "HEIF", ".hif"));
        var jpgPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "failure-window.jpg");
        var heifPath = CopyFixture("Fixtures/heif/color-srgb.heic", root, "failure-window.hif");
        var jpg = new ImageFile(new LocalFileRef(jpgPath));
        var heif = new ImageFile(new LocalFileRef(heifPath));
        var group = PhotoGroupMap.Build([jpg, heif], true, rules).GroupFor(jpg)!;

        var restoreEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var truthEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var truthRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var service = new RatingService(
            file => new FaultStore(XmpRatingStoreFactory.Create(file), failCommit: IsHeif(file.Name)))
        {
            DuringRestoreForTest = () =>
            {
                restoreEntered.TrySetResult();
                return restoreRelease.Task;
            },
            DuringReadTruthForTest = () =>
            {
                truthEntered.TrySetResult();
                return truthRelease.Task;
            },
        };

        var writeTask = service.SetRatingAsync(group, 5, safeMode: true);
        try
        {
            await restoreEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            c.True("逆序补偿期间写盘区间不归零", DiskWriteTracker.ActiveCount > 0);
            c.True("逆序补偿期间等待空闲不返回",
                !(await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromMilliseconds(50))));
            restoreRelease.TrySetResult();

            await truthEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            c.True("最终真值重读期间写盘区间不归零", DiskWriteTracker.ActiveCount > 0);
            c.True("最终真值重读期间等待空闲不返回",
                !(await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromMilliseconds(50))));
            truthRelease.TrySetResult();

            var result = await writeTask.WaitAsync(TimeSpan.FromSeconds(10));
            c.Equal("失败路径补偿完成归类 RolledBack", RatingWriteOutcome.RolledBack, result.Outcome);
            c.Equal("失败路径写盘区间结束后活跃计数归零", 0, DiskWriteTracker.ActiveCount);
            c.True("失败路径写盘区间结束后等待空闲立即成功",
                await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            restoreRelease.TrySetResult();
            truthRelease.TrySetResult();
        }
    }

    private static async Task CheckShutdownAdmissionGateAsync(Checks c, string root)
    {
        c.Section("关闭写盘准入闸后预检完成的请求零修改拒绝");

        var rules = Rules(("jpg", "JPG", ".jpg"));
        var photoPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "shutdown-gate.jpg");
        var original = await File.ReadAllBytesAsync(photoPath);
        var photo = new ImageFile(new LocalFileRef(photoPath));
        var group = PhotoGroupMap.Build([photo], false, rules).GroupFor(photo)!;

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredWriteWindow = false;
        var service = new RatingService(
            file => new HookedStore(
                XmpRatingStoreFactory.Create(file),
                afterPrepare: () =>
                {
                    entered.TrySetResult();
                    return release.Task;
                }))
        {
            BeforeFirstCommitForTest = () =>
            {
                enteredWriteWindow = true;
                return Task.CompletedTask;
            },
        };
        try
        {
            DiskWriteTracker.ResumeAccepting();
            c.True("准入闸初始受理新写入", DiskWriteTracker.IsAccepting);

            var writeTask = service.SetRatingAsync(group, 4, safeMode: true);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            c.Equal("预检阶段尚未登记写盘区间", 0, DiskWriteTracker.ActiveCount);

            DiskWriteTracker.StopAcceptingNew();
            c.True("关闭写盘准入闸", !DiskWriteTracker.IsAccepting);
            c.True("预检停驻时等待空闲立即成功",
                await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromSeconds(1)));

            release.TrySetResult();
            var result = await writeTask.WaitAsync(TimeSpan.FromSeconds(10));
            c.Equal("关闭闸后拒绝新评分写入", RatingWriteOutcome.Canceled, result.Outcome);
            c.True("关闭闸拒绝不产生物理修改", !result.AnyFileModified);
            c.Bytes("关闭闸拒绝后照片字节不变", original, await File.ReadAllBytesAsync(photoPath));
            c.True("关闭闸拒绝未进入首个提交阶段", !enteredWriteWindow);
            c.Equal("关闭闸拒绝从未进入写盘区间", 0, DiskWriteTracker.ActiveCount);
            c.True("关闭闸拒绝后等待空闲立即成功",
                await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            release.TrySetResult();
            DiskWriteTracker.ResumeAccepting();
        }
    }

    private static async Task CheckRestorationUnverifiedAsync(Checks c, string root)
    {
        c.Section("补偿未证实恢复时归类为 Partial");

        var rules = Rules(("jpg", "JPG", ".jpg"), ("heif", "HEIF", ".hif"));

        var noopJpgPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "unverified-noop.jpg");
        var noopHeifPath = CopyFixture("Fixtures/heif/color-srgb.heic", root, "unverified-noop.hif");
        var noopJpg = new ImageFile(new LocalFileRef(noopJpgPath));
        var noopHeif = new ImageFile(new LocalFileRef(noopHeifPath));
        var noopGroup = PhotoGroupMap.Build([noopJpg, noopHeif], true, rules).GroupFor(noopJpg)!;
        var noopService = new RatingService(
            file => new FaultStore(
                XmpRatingStoreFactory.Create(file),
                failCommit: IsHeif(file.Name),
                noopRestore: !IsHeif(file.Name)));
        var noopResult = await noopService.SetRatingAsync(noopGroup, 5, safeMode: true);
        c.Equal("补偿未实际回滚时返回 Partial", RatingWriteOutcome.Partial, noopResult.Outcome);
        c.True("补偿未实际回滚明示恢复后仍非原值",
            noopResult.Files.SelectMany(file => file.Sources)
                .Any(source => source.File.StorageId == noopJpg.File.StorageId
                    && source.CompensationError != null && source.After?.Value == 5));
        c.Equal("补偿未实际回滚后磁盘保留新值", 5,
            (await XmpRatingStoreFactory.Create(new LocalFileRef(noopJpgPath)).ReadAsync()).Value);

        var readFailJpgPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", root, "unverified-read.jpg");
        var readFailHeifPath = CopyFixture("Fixtures/heif/color-srgb.heic", root, "unverified-read.hif");
        var readFailJpg = new ImageFile(new LocalFileRef(readFailJpgPath));
        var readFailHeif = new ImageFile(new LocalFileRef(readFailHeifPath));
        var readFailGroup = PhotoGroupMap.Build([readFailJpg, readFailHeif], true, rules).GroupFor(readFailJpg)!;
        var readFailService = new RatingService(
            file => new FaultStore(
                XmpRatingStoreFactory.Create(file),
                failCommit: IsHeif(file.Name),
                failReadAfterRestore: !IsHeif(file.Name)));
        var readFailResult = await readFailService.SetRatingAsync(readFailGroup, 5, safeMode: true);
        c.Equal("恢复后真值重读失败时返回 Partial", RatingWriteOutcome.Partial, readFailResult.Outcome);
        c.True("恢复后真值重读失败明示补偿未证实",
            readFailResult.Files.SelectMany(file => file.Sources)
                .Any(source => source.File.StorageId == readFailJpg.File.StorageId
                    && source.CompensationError != null));
    }

    // ---------------------------------------------------------------- 受控并发与修订基线

    /// <summary>
    /// 受控并发与修订基线：用确定性屏障（测试钩子 + TaskCompletionSource）复现旧请求晚到、
    /// 写后闸门内排队、预检后外部替换、提交后外部修改、失败重试恢复、热缓存/快速打开修订保护
    /// 与 library.db/features.db 并发同步顺序。
    /// </summary>
    private static async Task CheckControlledConcurrencyAndRevisionAsync(Checks c, string root)
    {
        c.Section("受控并发与修订基线回归");
        PrefetchHarness.EnsureUi();
        UiDispatcher.Initialize(new InlineDispatcher());
        var previousProxyTarget = BitmapLoader.ProxyFitTarget;
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();
        try
        {
            await CheckDelayedOlderRequestSupersededAsync(c, root);
            await CheckQueuedBetweenWriteAndGateReleaseAsync(c, root);
            await CheckRapidBurstSupersededAsync(c, root);
            await CheckExternalReplacementBeforePrepareAsync(c, root);
            await CheckExternalModificationBetweenCommitAndVerifyAsync(c, root);
            await CheckFailureRecoveryAndRetryAsync(c, root);
            await CheckHotCacheAndFastOpenRevisionAsync(c, root);
            await CheckRatingDatabaseSyncOrderAsync(c, root);
        }
        finally
        {
            BitmapLoader.ClearCache();
            BitmapLoader.ProxyFitTarget = previousProxyTarget;
            UiDispatcher.Initialize(new InlineDispatcher());
        }
    }

    /// <summary>较旧请求暂停在组级写闸前，较新请求先完成；旧请求晚到只能被取代，且不污染最近写入结果。</summary>
    private static async Task CheckDelayedOlderRequestSupersededAsync(Checks c, string root)
    {
        var directory = CreateSubDir(root, "controlled-delayed-older");
        var path = CopyFixture("Fixtures/jpeg/color-srgb.jpg", directory, "delayed-older.jpg");
        BitmapLoader.ClearCache();
        using var main = TestPlatform.CreateMainViewModel();
        try
        {
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            c.True("延迟旧请求前置：目录评分就绪",
                await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5)));
            var photo = main.FolderVM.AllFiles.Single();
            main.FileVM.ThumbnailList.StopThumbnailLoading();
            c.Equal("延迟旧请求前置：初始三星", 3, photo.Rating);

            var oldPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var coordinator = main.RatingCoordinator;
            coordinator.BeforeAcquireGroupGateForTest = async (_, rating) =>
            {
                if (rating != 4) return;
                oldPaused.TrySetResult();
                await releaseOld.Task.ConfigureAwait(false);
            };
            try
            {
                var oldTask = main.SetRatingWithResultAsync(photo, 4);
                await oldPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var newOutcome = await main.SetRatingWithResultAsync(photo, 5)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                c.Equal("较新请求五星写入成功", RatingWriteOutcome.Applied, newOutcome);
                c.Equal("较新请求后磁盘为五星", 5, await ReadDiskRatingAsync(path));
                c.Equal("较新请求后内存星级为五星", 5, photo.Rating);

                releaseOld.TrySetResult();
                var oldOutcome = await oldTask.WaitAsync(TimeSpan.FromSeconds(10));
                c.Equal("延迟旧请求四星被取代", RatingWriteOutcome.Superseded, oldOutcome);
                c.Equal("旧请求晚到不覆盖磁盘五星", 5, await ReadDiskRatingAsync(path));
                c.Equal("旧请求晚到不覆盖内存五星", 5, photo.Rating);
                c.Equal("旧请求晚到不污染最近写入结果", RatingWriteOutcome.Applied, main.LastRatingWriteOutcome);
            }
            finally
            {
                coordinator.BeforeAcquireGroupGateForTest = null;
                releaseOld.TrySetResult();
                BitmapLoader.ClearCache();
            }
        }
        finally
        {
            main.RatingCoordinator.BeforeAcquireGroupGateForTest = null;
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>上一个请求完成写盘与自写修订确认后仍持有组闸，此时排队的下一请求不得被误判为外部修改。</summary>
    private static async Task CheckQueuedBetweenWriteAndGateReleaseAsync(Checks c, string root)
    {
        var directory = CreateSubDir(root, "controlled-queued-gate-release");
        var path = CopyFixture("Fixtures/jpeg/color-srgb.jpg", directory, "queued-gate-release.jpg");
        BitmapLoader.ClearCache();
        using var main = TestPlatform.CreateMainViewModel();
        try
        {
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            c.True("写后闸门前置：目录评分就绪",
                await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5)));
            var photo = main.FolderVM.AllFiles.Single();
            main.FileVM.ThumbnailList.StopThumbnailLoading();
            c.Equal("写后闸门前置：初始三星", 3, photo.Rating);

            var fourWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFourGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var coordinator = main.RatingCoordinator;
            coordinator.AfterFileWriteBeforeReleaseGateForTest = async (_, rating, _) =>
            {
                if (rating != 4) return;
                fourWritten.TrySetResult();
                await releaseFourGate.Task.ConfigureAwait(false);
            };
            try
            {
                var task4 = main.SetRatingWithResultAsync(photo, 4);
                await fourWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
                c.Equal("暂停期间磁盘已写为四星", 4, await ReadDiskRatingAsync(path));

                var task5 = main.SetRatingWithResultAsync(photo, 5);
                releaseFourGate.TrySetResult();

                var outcome4 = await task4.WaitAsync(TimeSpan.FromSeconds(10));
                var outcome5 = await task5.WaitAsync(TimeSpan.FromSeconds(10));
                c.Equal("写后闸门释放前的排队请求四星成功", RatingWriteOutcome.Applied, outcome4);
                c.Equal("写后闸门内排队的五星成功不被误判外部修改", RatingWriteOutcome.Applied, outcome5);
                c.Equal("连续写入后磁盘为五星", 5, await ReadDiskRatingAsync(path));
                c.Equal("连续写入后内存星级为五星", 5, photo.Rating);
            }
            finally
            {
                coordinator.AfterFileWriteBeforeReleaseGateForTest = null;
                releaseFourGate.TrySetResult();
                BitmapLoader.ClearCache();
            }
        }
        finally
        {
            main.RatingCoordinator.AfterFileWriteBeforeReleaseGateForTest = null;
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>一星起步的 3→4→5 快速连按：中间请求被取代，首尾均成功且最终收敛为五星。</summary>
    private static async Task CheckRapidBurstSupersededAsync(Checks c, string root)
    {
        var directory = CreateSubDir(root, "controlled-rapid-burst");
        var path = CopyFixture("Fixtures/jpeg/color-srgb.jpg", directory, "rapid-burst.jpg");
        await XmpRatingStoreFactory.Create(new LocalFileRef(path)).WriteAsync(1, safeMode: true);
        BitmapLoader.ClearCache();
        using var main = TestPlatform.CreateMainViewModel();
        try
        {
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            c.True("快速连按前置：目录评分就绪",
                await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5)));
            var photo = main.FolderVM.AllFiles.Single();
            main.FileVM.ThumbnailList.StopThumbnailLoading();
            c.Equal("快速连按前置：初始一星", 1, photo.Rating);

            var threeWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseThreeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var coordinator = main.RatingCoordinator;
            coordinator.AfterFileWriteBeforeReleaseGateForTest = async (_, rating, _) =>
            {
                if (rating != 3) return;
                threeWritten.TrySetResult();
                await releaseThreeGate.Task.ConfigureAwait(false);
            };
            try
            {
                var task3 = main.SetRatingWithResultAsync(photo, 3);
                await threeWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // 请求 3 仍持有组闸；4 与 5 依调用顺序同步登记为更后的序号。
                var task4 = main.SetRatingWithResultAsync(photo, 4);
                var task5 = main.SetRatingWithResultAsync(photo, 5);
                releaseThreeGate.TrySetResult();

                c.Equal("快速连按首个请求三星成功",
                    RatingWriteOutcome.Applied, await task3.WaitAsync(TimeSpan.FromSeconds(10)));
                c.Equal("快速连按中间请求四星被取代",
                    RatingWriteOutcome.Superseded, await task4.WaitAsync(TimeSpan.FromSeconds(10)));
                c.Equal("快速连按最后请求五星成功",
                    RatingWriteOutcome.Applied, await task5.WaitAsync(TimeSpan.FromSeconds(10)));
                c.Equal("快速连按最终磁盘为五星", 5, await ReadDiskRatingAsync(path));
                c.Equal("快速连按最终内存为五星", 5, photo.Rating);
            }
            finally
            {
                coordinator.AfterFileWriteBeforeReleaseGateForTest = null;
                releaseThreeGate.TrySetResult();
                BitmapLoader.ClearCache();
            }
        }
        finally
        {
            main.RatingCoordinator.AfterFileWriteBeforeReleaseGateForTest = null;
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>预检与 Prepare 之间文件被外部替换：不得把新文件当基线写入，并失效旧缓存条目。</summary>
    private static async Task CheckExternalReplacementBeforePrepareAsync(Checks c, string root)
    {
        var directory = CreateSubDir(root, "controlled-replace-before-prepare");
        var path = CopyFixture("Fixtures/jpeg/color-srgb.jpg", directory, "replace-before-prepare.jpg");
        BitmapLoader.ClearCache();
        using var main = TestPlatform.CreateMainViewModel();
        try
        {
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            c.True("预检后替换前置：目录评分就绪",
                await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5)));
            var photo = main.FolderVM.AllFiles.Single();
            main.FileVM.ThumbnailList.StopThumbnailLoading();
            c.Equal("预检后替换前置：初始三星", 3, photo.Rating);

            var warmed = await BitmapLoader.GetBitmapAsync(
                photo.File, DecodePriority.P0_Current, CancellationToken.None);
            c.True("预检后替换前置：旧 Full 已入缓存",
                warmed != null && BitmapLoader.IsInCache(photo.File.StorageId.Value, ImageSizeClass.Full));
            warmed?.Release();
            if (warmed == null) return;
            c.True("预检后替换前置：已观察修订非空", photo.ObservedContentRevision != null);

            var service = main.RatingCoordinator.RatingServiceForTest;
            service.BeforePrepareSourceForTest = async (_, rating) =>
            {
                if (rating != 4) return;
                await File.WriteAllBytesAsync(path,
                    await File.ReadAllBytesAsync("Fixtures/jpeg/orientation-6.jpg"));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
            };
            try
            {
                var outcome = await main.SetRatingWithResultAsync(photo, 4)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                var diskRating = await ReadDiskRatingAsync(path);
                c.Equal("预检与 Prepare 之间外部替换判回滚", RatingWriteOutcome.RolledBack, outcome);
                c.Equal("外部替换后的新文件保留原星级", 0, diskRating);
                c.True("外部替换后的新文件未被写为四星", diskRating != 4);
                c.True("外部修订拒绝失效旧 Full 缓存条目",
                    !BitmapLoader.IsInCache(photo.File.StorageId.Value, ImageSizeClass.Full));
            }
            finally
            {
                service.BeforePrepareSourceForTest = null;
                BitmapLoader.ClearCache();
            }
        }
        finally
        {
            main.RatingCoordinator.RatingServiceForTest.BeforePrepareSourceForTest = null;
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>提交完成与写后验证之间文件被外部替换：不得以 Applied 收尾。</summary>
    private static async Task CheckExternalModificationBetweenCommitAndVerifyAsync(Checks c, string root)
    {
        var directory = CreateSubDir(root, "controlled-modify-after-commit");
        var path = CopyFixture("Fixtures/jpeg/color-srgb.jpg", directory, "modify-after-commit.jpg");
        BitmapLoader.ClearCache();
        using var main = TestPlatform.CreateMainViewModel();
        try
        {
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            c.True("提交后外部修改前置：目录评分就绪",
                await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5)));
            var photo = main.FolderVM.AllFiles.Single();
            main.FileVM.ThumbnailList.StopThumbnailLoading();
            c.Equal("提交后外部修改前置：初始三星", 3, photo.Rating);

            var service = main.RatingCoordinator.RatingServiceForTest;
            service.AfterCommitBeforeVerifyForTest = async (_, rating) =>
            {
                if (rating != 4) return;
                await File.WriteAllBytesAsync(path,
                    await File.ReadAllBytesAsync("Fixtures/jpeg/orientation-6.jpg"));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
            };
            try
            {
                var outcome = await main.SetRatingWithResultAsync(photo, 4)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                c.True("提交后验证前外部修改不返回 Applied",
                    outcome is RatingWriteOutcome.RolledBack or RatingWriteOutcome.Partial,
                    $"实际结果 {outcome}");
                c.True("提交后验证前外部修改的新文件未被写为四星",
                    await ReadDiskRatingAsync(path) != 4);
            }
            finally
            {
                service.AfterCommitBeforeVerifyForTest = null;
                BitmapLoader.ClearCache();
            }
        }
        finally
        {
            main.RatingCoordinator.RatingServiceForTest.AfterCommitBeforeVerifyForTest = null;
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>外部替换拒绝后会话重载新像素与新展示修订，重试评分可正常成功。</summary>
    private static async Task CheckFailureRecoveryAndRetryAsync(Checks c, string root)
    {
        var directory = CreateSubDir(root, "controlled-retry-after-replace");
        var path = CopyFixture("Fixtures/jpeg/color-srgb.jpg", directory, "retry-after-replace.jpg");
        BitmapLoader.ClearCache();
        using var main = TestPlatform.CreateMainViewModel();
        try
        {
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            c.True("外部替换重试前置：目录评分就绪",
                await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5)));
            var photo = main.FolderVM.AllFiles.Single();
            main.FileVM.ThumbnailList.StopThumbnailLoading();
            c.Equal("外部替换重试前置：初始三星", 3, photo.Rating);

            using var session = new PhotoLoadSession();
            var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnInitialChanged()
            {
                if (session.IsDisplaying(photo.File) && session.DisplayedRevision != null)
                    displayed.TrySetResult();
            }

            session.Changed += OnInitialChanged;
            try
            {
                session.UpdateViewport(2000, 1500, needsFull: true);
                session.SetFile(photo.File);
                OnInitialChanged();
                await displayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                session.Changed -= OnInitialChanged;
            }

            var oldImage = session.Image;
            var oldRev = session.DisplayedRevision;
            c.True("外部替换重试前置：旧像素上屏并带展示修订", oldImage != null && oldRev != null);
            if (oldImage == null || oldRev is not { } oldRevision) return;

            await File.WriteAllBytesAsync(path,
                await File.ReadAllBytesAsync("Fixtures/jpeg/orientation-6.jpg"));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));

            var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnReloadedChanged()
            {
                if (session.Image != null && !ReferenceEquals(session.Image, oldImage)
                    && session.DisplayedRevision is { } current
                    && !oldRevision.Matches(current))
                {
                    reloaded.TrySetResult();
                }
            }

            session.Changed += OnReloadedChanged;
            try
            {
                var firstOutcome = await main.SetRatingWithResultAsync(photo, 4)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                c.Equal("外部替换后首次评分写回被拒绝", RatingWriteOutcome.RolledBack, firstOutcome);
                c.Equal("首次拒绝后磁盘保留新文件原星级", 0, await ReadDiskRatingAsync(path));

                await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                c.True("外部修订拒绝后会话重载新像素",
                    session.Image != null && !ReferenceEquals(session.Image, oldImage));
                c.True("外部修订拒绝后会话展示修订更新",
                    session.DisplayedRevision is { } reloadedRevision
                    && !oldRevision.Matches(reloadedRevision));

                var retryOutcome = await main.SetRatingWithResultAsync(photo, 4)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                c.Equal("失败恢复后重试写回成功", RatingWriteOutcome.Applied, retryOutcome);
                c.Equal("重试成功后磁盘为四星", 4, await ReadDiskRatingAsync(path));
            }
            finally
            {
                session.Changed -= OnReloadedChanged;
            }
        }
        finally
        {
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>热缓存展示修订与快速打开已观察修订两条路径都要拦住外部替换后的误写。</summary>
    private static async Task CheckHotCacheAndFastOpenRevisionAsync(Checks c, string root)
    {
        await CheckHotCacheDisplayedRevisionProtectsRatingAsync(c, root);
        await CheckFastOpenObservedRevisionProtectsRatingAsync(c, root);
    }

    /// <summary>未读元数据（ObservedContentRevision 为 null）但热缓存展示带修订时，外部替换仍被拒绝。</summary>
    private static async Task CheckHotCacheDisplayedRevisionProtectsRatingAsync(Checks c, string root)
    {
        var directory = CreateSubDir(root, "controlled-hot-cache-revision");
        var path = CopyFixture("Fixtures/jpeg/color-srgb.jpg", directory, "hot-cache-revision.jpg");
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();
        using var main = TestPlatform.CreateMainViewModel();
        try
        {
            var fileRef = new LocalFileRef(path);
            var warmed = await BitmapLoader.GetBitmapAsync(
                fileRef, DecodePriority.P0_Current, CancellationToken.None);
            c.True("热缓存修订前置：Full 已预热入缓存",
                warmed != null && BitmapLoader.IsInCache(fileRef.StorageId.Value, ImageSizeClass.Full));
            warmed?.Release();
            if (warmed == null) return;

            var photo = new ImageFile(new LocalFileRef(path));
            c.Equal("热缓存修订前置：未枚举快照的已观察修订为 null", null, photo.ObservedContentRevision);

            using var session = new PhotoLoadSession();
            session.UpdateViewport(2000, 1500, needsFull: true);
            session.SetFile(photo.File);
            c.True("热缓存命中同步上屏并携带展示修订",
                session.IsDisplaying(photo.File) && session.DisplayedRevision != null);
            var oldImage = session.Image;
            var oldRev = session.DisplayedRevision;
            if (oldImage == null || oldRev is not { } oldRevision) return;

            await File.WriteAllBytesAsync(path,
                await File.ReadAllBytesAsync("Fixtures/jpeg/orientation-6.jpg"));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));

            var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnReloadedChanged()
            {
                if (session.Image != null && !ReferenceEquals(session.Image, oldImage)
                    && session.DisplayedRevision is { } current
                    && !oldRevision.Matches(current))
                {
                    reloaded.TrySetResult();
                }
            }

            session.Changed += OnReloadedChanged;
            try
            {
                var outcome = await main.SetRatingWithResultAsync(photo, 4)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                c.Equal("无已观察修订但热缓存展示修订仍拦住外部替换评分",
                    RatingWriteOutcome.RolledBack, outcome);
                c.Equal("热缓存展示修订保护后磁盘保持新文件原星级", 0, await ReadDiskRatingAsync(path));
                await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                c.True("热缓存外部修订失效后会话重载新像素",
                    session.Image != null && !ReferenceEquals(session.Image, oldImage));
            }
            finally
            {
                session.Changed -= OnReloadedChanged;
            }
        }
        finally
        {
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>快速打开仅加载星级就补齐已观察修订，外部替换后评分仍被拒绝。</summary>
    private static async Task CheckFastOpenObservedRevisionProtectsRatingAsync(Checks c, string root)
    {
        var directory = CreateSubDir(root, "controlled-fast-open-revision");
        var path = CopyFixture("Fixtures/jpeg/color-srgb.jpg", directory, "fast-open-revision.jpg");
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();
        using var main = TestPlatform.CreateMainViewModel();
        try
        {
            var photo = new ImageFile(new LocalFileRef(path));
            c.True("快速打开前置：构造时未观察修订", photo.ObservedContentRevision == null);
            await photo.LoadRatingOnlyAsync();
            c.True("快速打开仅加载星级后已观察修订非空", photo.ObservedContentRevision != null);
            c.Equal("快速打开仅加载星级读得初始三星", 3, photo.Rating);

            await File.WriteAllBytesAsync(path,
                await File.ReadAllBytesAsync("Fixtures/jpeg/orientation-6.jpg"));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));

            var outcome = await main.SetRatingWithResultAsync(photo, 4)
                .WaitAsync(TimeSpan.FromSeconds(10));
            c.Equal("快速打开基线仍拦住外部替换评分", RatingWriteOutcome.RolledBack, outcome);
            c.Equal("快速打开保护后磁盘保持新文件原星级", 0, await ReadDiskRatingAsync(path));
        }
        finally
        {
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>
    /// 受控 3→4→5 并发：3 写盘后暂停于释放组闸前，4 暂停于组闸前，5 在组闸外排队；
    /// 3 的 features.db 同步停在同步钩子直到 5 已完成库写入与文件应用，验证
    /// library.db 与 features.db 最终都收敛为五星、旧序列 3 被跳过且 4 被取代。
    /// </summary>
    private static async Task CheckRatingDatabaseSyncOrderAsync(Checks c, string root)
    {
        var directory = CreateSubDir(root, "controlled-db-sync-order");
        var path = CopyFixture("Fixtures/jpeg/color-srgb.jpg", directory, "db-sync-order.jpg");
        await XmpRatingStoreFactory.Create(new LocalFileRef(path)).WriteAsync(1, safeMode: true);
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();
        using var main = TestPlatform.CreateMainViewModel();
        try
        {
            c.True("评分库同步前置：产品开放策略保持关闭", !FeatureExposurePolicy.IsRatingDatabaseAvailable);

            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            c.True("评分库同步前置：目录评分就绪",
                await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5)));
            var photo = main.FolderVM.AllFiles.Single();
            main.FileVM.ThumbnailList.StopThumbnailLoading();
            c.Equal("评分库同步前置：初始一星", 1, photo.Rating);

            // JPEG 夹具无拍摄时间 EXIF：显式注入确定性身份让 library.db 资产解析不依赖夹具元数据。
            var identity = new PhotoIdentityProbe(
                imageUniqueId: "wave2-e2-db-sync-order-001",
                captureWallTime: new DateTime(2042, 7, 15, 23, 45, 12, DateTimeKind.Unspecified),
                originalStem: photo.FileStem,
                cameraModel: "CoreContractCheckCam");
            var exif = await photo.LoadExifDataAsync();
            c.True("评分库同步前置：已加载照片修改时间", photo.ModifiedDate != null);
            photo.ApplyIdentityProbe(identity);
            var seedInput = ExifFingerprintFactory.BuildInput(photo.Name, exif, photo.ModifiedDate?.UtcDateTime);
            c.True("评分库同步前置：可计算 features.db 指纹", seedInput != null);
            if (seedInput == null) return;
            var fingerprint = PhotoFingerprint.Compute(seedInput);
            c.True("评分库同步前置：features.db 预置行成功",
                await PhotoDatabase.WriteIndexedAsync(seedInput, fingerprint, modelId: string.Empty,
                    clsBlob: null, patchBlob: null, cvGridBlob: null, cvSpec: null));
            await PhotoDatabase.UpdateRatingAsync(fingerprint, 1);
            c.Equal("评分库同步前置：features.db 预置一星",
                1, (await PhotoDatabase.GetAsync(fingerprint))?.Rating ?? -1);

            var coordinator = main.RatingCoordinator;
            var threeGateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var threeWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fourPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fourRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fiveDatabasePaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fiveDatabaseRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var threeFeaturesPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var threeFeaturesRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fiveFeaturesEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var featuresRatings = new List<int>();
            try
            {
                main.Settings.EnableRatingDatabase = true;
                main.Settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.FileAndDatabase;
                coordinator.ForceDatabaseRatingAvailableForTest = true;
                c.True("强制数据库可用下产品开放策略仍保持关闭", !FeatureExposurePolicy.IsRatingDatabaseAvailable);
                c.True("契约测试协调器数据库写路径可用", coordinator.IsDatabaseRatingAvailable);

                coordinator.BeforeAcquireGroupGateForTest = async (_, rating) =>
                {
                    if (rating != 4) return;
                    fourPaused.TrySetResult();
                    await fourRelease.Task.ConfigureAwait(false);
                };
                coordinator.AfterFileWriteBeforeReleaseGateForTest = async (_, rating, _) =>
                {
                    if (rating != 3) return;
                    threeWritten.TrySetResult();
                    await threeGateRelease.Task.ConfigureAwait(false);
                };
                coordinator.BeforeDatabaseSyncForTest = async (_, rating) =>
                {
                    if (rating != 5) return;
                    fiveDatabasePaused.TrySetResult();
                    await fiveDatabaseRelease.Task.ConfigureAwait(false);
                };
                coordinator.BeforeFeaturesDbSyncForTest = async (_, rating) =>
                {
                    lock (featuresRatings) featuresRatings.Add(rating);
                    if (rating == 3)
                    {
                        threeFeaturesPaused.TrySetResult();
                        await threeFeaturesRelease.Task.ConfigureAwait(false);
                    }
                    else if (rating == 5)
                    {
                        fiveFeaturesEntered.TrySetResult();
                    }
                };

                var task3 = main.SetRatingWithResultAsync(photo, 3);
                await threeWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var task4 = main.SetRatingWithResultAsync(photo, 4);
                await fourPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // 3 仍停在写后闸门钩子内：此刻 5 入队在组闸外，序号顺序为 3 < 4 < 5。
                var task5 = main.SetRatingWithResultAsync(photo, 5);
                threeGateRelease.TrySetResult();

                await Task.WhenAll(
                        threeFeaturesPaused.Task.WaitAsync(TimeSpan.FromSeconds(5)),
                        fiveDatabasePaused.Task.WaitAsync(TimeSpan.FromSeconds(5)))
                    .WaitAsync(TimeSpan.FromSeconds(10));
                c.Equal("五星应用前 features.db 保持预置一星",
                    1, (await PhotoDatabase.GetAsync(fingerprint))?.Rating ?? -1);

                fiveDatabaseRelease.TrySetResult();
                c.Equal("库同步并发请求三星成功",
                    RatingWriteOutcome.Applied, await task3.WaitAsync(TimeSpan.FromSeconds(10)));
                c.Equal("库同步并发请求五星成功",
                    RatingWriteOutcome.Applied, await task5.WaitAsync(TimeSpan.FromSeconds(10)));

                var found = await PhotoLibraryDatabase.FindAssetAsync(identity);
                c.True("库同步后 library.db 可按身份找到资产", found.Candidate != null);
                if (found.Candidate?.AssetId is { } assetId)
                {
                    var libraryRating = await PhotoLibraryDatabase.GetRatingAsync(assetId);
                    c.Equal("library.db 最终为五星不被旧请求覆盖", 5, libraryRating?.Value);
                }

                threeFeaturesRelease.TrySetResult();
                await fiveFeaturesEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                c.True("features.db 最终为五星（旧序列三星被跳过）",
                    await WaitUntilAsync(
                        async () => (await PhotoDatabase.GetAsync(fingerprint))?.Rating == 5,
                        TimeSpan.FromSeconds(5)));
                int[] recordedRatings;
                lock (featuresRatings) recordedRatings = featuresRatings.ToArray();
                c.Equal("features.db 同步只触发三星与五星序列", "3,5", string.Join(",", recordedRatings));

                fourRelease.TrySetResult();
                c.Equal("库同步并发被暂停的四星请求最终被取代",
                    RatingWriteOutcome.Superseded, await task4.WaitAsync(TimeSpan.FromSeconds(10)));
                c.Equal("库同步并发后内存星级为五星", 5, photo.Rating);
                c.Equal("库同步并发后磁盘为五星", 5, await ReadDiskRatingAsync(path));
                c.True("评分与特征同步全部完成后释放组引用",
                    await WaitUntilAsync(() => coordinator.ActiveWriteGroupCount == 0, TimeSpan.FromSeconds(5)));
            }
            finally
            {
                threeGateRelease.TrySetResult();
                fourRelease.TrySetResult();
                fiveDatabaseRelease.TrySetResult();
                threeFeaturesRelease.TrySetResult();
                coordinator.BeforeAcquireGroupGateForTest = null;
                coordinator.AfterFileWriteBeforeReleaseGateForTest = null;
                coordinator.BeforeDatabaseSyncForTest = null;
                coordinator.BeforeFeaturesDbSyncForTest = null;
                coordinator.ForceDatabaseRatingAvailableForTest = false;
                main.Settings.EnableRatingDatabase = false;
                BitmapLoader.ClearCache();
            }
        }
        finally
        {
            main.RatingCoordinator.BeforeAcquireGroupGateForTest = null;
            main.RatingCoordinator.AfterFileWriteBeforeReleaseGateForTest = null;
            main.RatingCoordinator.BeforeDatabaseSyncForTest = null;
            main.RatingCoordinator.BeforeFeaturesDbSyncForTest = null;
            main.RatingCoordinator.ForceDatabaseRatingAvailableForTest = false;
            BitmapLoader.ClearCache();
        }
    }

    private static string CreateSubDir(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task<int> ReadDiskRatingAsync(string path)
    {
        var snapshot = await XmpRatingStoreFactory.Create(new LocalFileRef(path)).ReadAsync();
        return snapshot.ValueOrNull ?? -999;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10).ConfigureAwait(false);
        }

        return condition();
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition().ConfigureAwait(false)) return true;
            await Task.Delay(10).ConfigureAwait(false);
        }

        return await condition().ConfigureAwait(false);
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public IScheduler MainThreadScheduler { get; } = ImmediateScheduler.Instance;

        public bool CheckAccess() => true;

        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();

        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
            => Task.FromResult(func());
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

    private static bool IsHeif(string name) =>
        string.Equals(Path.GetExtension(name), ".hif", StringComparison.OrdinalIgnoreCase);

    /// <summary>可注入提交失败、空补偿或恢复后重读失败的存储包装。</summary>
    private sealed class FaultStore : IXmpRatingStore
    {
        private readonly IXmpRatingStore _inner;
        private readonly bool _failCommit;
        private readonly bool _noopRestore;
        private readonly bool _failReadAfterRestore;
        private int _readFailureArmed;

        public FaultStore(
            IXmpRatingStore inner,
            bool failCommit = false,
            bool noopRestore = false,
            bool failReadAfterRestore = false)
        {
            _inner = inner;
            _failCommit = failCommit;
            _noopRestore = noopRestore;
            _failReadAfterRestore = failReadAfterRestore;
        }

        public Task<XmpRatingSnapshot> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _readFailureArmed) != 0)
                throw new StorageException(StorageError.IoError, "注入真值重读失败");
            return _inner.ReadAsync(cancellationToken);
        }

        public Task<XmpRatingPreparation> PrepareAsync(
            int rating,
            bool safeMode,
            CancellationToken cancellationToken = default) =>
            _inner.PrepareAsync(rating, safeMode, cancellationToken);

        public Task<XmpRatingWriteReceipt> CommitAsync(
            XmpRatingPreparation preparation,
            CancellationToken cancellationToken = default)
        {
            if (_failCommit) throw new StorageException(StorageError.IoError, "注入写失败");
            return _inner.CommitAsync(preparation, cancellationToken);
        }

        public async Task RestoreAsync(
            XmpRatingWriteReceipt receipt,
            CancellationToken cancellationToken = default)
        {
            if (_noopRestore) return;
            await _inner.RestoreAsync(receipt, cancellationToken).ConfigureAwait(false);
            if (_failReadAfterRestore) Volatile.Write(ref _readFailureArmed, 1);
        }
    }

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
