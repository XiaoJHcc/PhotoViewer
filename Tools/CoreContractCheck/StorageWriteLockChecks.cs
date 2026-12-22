using System.Text;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// STOR-09 进程级物理写事务锁与写方接线自检：多锁排序去重、取消释放、条目回收互斥、
/// 本地缺失子文件身份一致性，以及 <see cref="RatingService"/> / <see cref="RatingSyncExecutor"/> 锁内复核与新建清理。
/// 只操作传入的临时目录与内存构造的计划，不写数据库资产。
/// </summary>
internal static class StorageWriteLockChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        var dir = Path.Combine(root, "storage-write-lock");
        Directory.CreateDirectory(dir);

        await CheckDedupAndExclusionAsync(c);
        await CheckReverseOrderMultiLockAsync(c);
        await CheckPartialAcquireCancelAsync(c);
        await CheckChildIdentityAsync(c, Path.Combine(dir, "child-identity"));
        await CheckRatingServicePhysicalLockAsync(c, Path.Combine(dir, "service-lock"));
        await CheckRatingSyncCreateAndCleanupAsync(c, Path.Combine(dir, "sync-lock"));
    }

    private static StorageItemId LockKey(string suffix) =>
        StorageItemId.FromProvider("stor9-selftest", Guid.NewGuid().ToString("N") + suffix);

    private static async Task CheckDedupAndExclusionAsync(Checks c)
    {
        c.Section("STOR-09 锁键去重与并发独占");

        var keyA = LockKey(":a");
        var keyB = LockKey(":b");
        int baseline = StorageWriteLock.TrackedKeyCount;

        var lease = await StorageWriteLock.AcquireAsync([keyB, keyA, keyB, keyA]).WaitAsync(TimeSpan.FromSeconds(5));
        c.Pass("重复键集合一次获取成功（未因重复键自锁）");

        var contenderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contender = Task.Run(async () =>
        {
            using var inner = await StorageWriteLock.AcquireAsync([keyA]).ConfigureAwait(false);
            contenderEntered.TrySetResult();
        });

        await Task.Delay(150).ConfigureAwait(false);
        c.True("持有期间同键其他请求保持阻塞", !contenderEntered.Task.IsCompleted);

        lease.Dispose();
        lease.Dispose();
        await contender.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("释放后其他请求取得同一把锁（Dispose 幂等）", contenderEntered.Task.IsCompleted);

        using (await StorageWriteLock.AcquireAsync(Array.Empty<StorageItemId>()).WaitAsync(TimeSpan.FromSeconds(2)))
        {
            c.Pass("空目标集合返回可释放句柄");
        }

        await Task.Delay(50).ConfigureAwait(false);
        c.Equal("全部释放后字典空条目回收", baseline, StorageWriteLock.TrackedKeyCount);
    }

    private static async Task CheckReverseOrderMultiLockAsync(Checks c)
    {
        c.Section("STOR-09 逆序多锁不死锁与临界区互斥");

        var rootKey = "lock-" + Guid.NewGuid().ToString("N");
        var a = StorageItemId.FromProvider("stor9-selftest", rootKey + "-a");
        var b = StorageItemId.FromProvider("stor9-selftest", rootKey + "-b");
        var d = StorageItemId.FromProvider("stor9-selftest", rootKey + "-c");
        int baseline = StorageWriteLock.TrackedKeyCount;

        int inside = 0;
        int maxInside = 0;
        var shared = new List<int>();

        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            for (int i = 0; i < 60; i++)
            {
                var targets = ((worker + i) % 4) switch
                {
                    0 => new[] { a, b, d },
                    1 => new[] { d, b, a },
                    2 => new[] { b, a, d },
                    _ => new[] { d, a, b, a, d },
                };
                using var lease = await StorageWriteLock.AcquireAsync(targets).ConfigureAwait(false);
                int now = Interlocked.Increment(ref inside);
                maxInside = Math.Max(maxInside, now);
                shared.Add(i);
                shared.RemoveAt(shared.Count - 1);
                await Task.Yield();
                Interlocked.Decrement(ref inside);
            }
        })).ToArray();

        try
        {
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            c.True("8 路逆序/交叉多锁并发完成不死锁", true);
        }
        catch (Exception exception)
        {
            c.Fail("8 路逆序/交叉多锁并发完成不死锁", exception.Message);
        }

        c.Equal("全部临界区退出", 0, inside);
        c.Equal("共享非线程安全临界区最大并发始终为 1", 1, maxInside);

        // 持锁释放瞬间多个新等待者交接：entry 不得被提前摘除或遗留引用计数。
        var handoffKey = LockKey(":handoff");
        for (int round = 0; round < 30; round++)
        {
            var holder = await StorageWriteLock.AcquireAsync([handoffKey]).ConfigureAwait(false);
            var w1 = StorageWriteLock.AcquireAsync([handoffKey]);
            var w2 = StorageWriteLock.AcquireAsync([handoffKey]);
            holder.Dispose();
            using (await w1.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) { }
            using (await w2.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) { }
        }

        await Task.Delay(50).ConfigureAwait(false);
        c.Equal("高并发与多等待者交接后字典条目全部回收", baseline, StorageWriteLock.TrackedKeyCount);
    }

    private static async Task CheckPartialAcquireCancelAsync(Checks c)
    {
        c.Section("STOR-09 部分获取后取消全部释放");

        var prefix = "cancel-" + Guid.NewGuid().ToString("N");
        var keyA = StorageItemId.FromProvider("stor9-selftest", prefix + ":01-a");
        var keyB = StorageItemId.FromProvider("stor9-selftest", prefix + ":02-b");
        int baseline = StorageWriteLock.TrackedKeyCount;

        var holdB = await StorageWriteLock.AcquireAsync([keyB]).ConfigureAwait(false);
        Task<IDisposable>? probeB = null;
        using var cts = new CancellationTokenSource();
        // 逆序传入，验证内部先取 Ordinal 靠前的 keyA，再在 keyB 上阻塞。
        var pending = StorageWriteLock.AcquireAsync([keyB, keyA], cts.Token);
        try
        {
            await Task.Delay(150).ConfigureAwait(false);
            c.True("已取得部分键、等待后续键时任务未完成", !pending.IsCompleted);
            cts.Cancel();

            await c.ThrowsAssignableAsync<OperationCanceledException>(
                "等待锁取消抛出 OperationCanceledException",
                async () => _ = await pending.ConfigureAwait(false));

            using (await StorageWriteLock.AcquireAsync([keyA]).WaitAsync(TimeSpan.FromSeconds(2)))
            {
                c.Pass("取消后已获取的前序 keyA 已释放");
            }

            probeB = StorageWriteLock.AcquireAsync([keyB]);
            await Task.Delay(100).ConfigureAwait(false);
            c.True("取消清理未误释放他人持有的 keyB", !probeB.IsCompleted);
        }
        finally
        {
            holdB.Dispose();
        }

        using (await probeB!.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) { }
        c.Pass("释放 keyB 后后到的等待者正常接管并释放");
        await c.ThrowsAssignableAsync<OperationCanceledException>(
            "预先取消的令牌不残留已获取锁",
            () => StorageWriteLock.AcquireAsync([keyA], new CancellationToken(canceled: true)));

        await Task.Delay(50).ConfigureAwait(false);
        c.Equal("取消全部收尾后字典无残留条目", baseline, StorageWriteLock.TrackedKeyCount);
    }

    private static async Task CheckChildIdentityAsync(Checks c, string dir)
    {
        c.Section("STOR-09 本地缺失子文件身份一致性与非本地拒绝");
        Directory.CreateDirectory(dir);
        var folder = new LocalFolderRef(dir);
        var expected = StorageWriteLock.GetChildStorageId(folder, "new-photo.xmp");

        var before = await folder.FindFileAsync("new-photo.xmp");
        c.True("子文件创建前目录中不存在该文件", before is null);

        var payload = MinimalXmpSidecarBuilder.BuildBytes(3);
        var created = await folder.CreateFileWithContentAsync(
            "new-photo.xmp",
            (stream, token) => stream.WriteAsync(payload, token).AsTask());
        c.SameId("缺失子文件预计算身份 == 新建返回引用 StorageId", expected, created.StorageId);

        var found = await folder.FindFileAsync("new-photo.xmp");
        c.SameId("缺失子文件预计算身份 == FindFileAsync 身份", expected, found!.StorageId);

        var local = new LocalFileRef(Path.Combine(dir, "new-photo.xmp"));
        c.SameId("缺失子文件预计算身份 == 新建后 LocalFileRef 身份", expected, local.StorageId);

        IStorageItemRef? enumerated = null;
        await foreach (var item in folder.GetItemsAsync())
        {
            if (string.Equals(item.Name, "new-photo.xmp", StringComparison.Ordinal)) enumerated = item;
        }
        c.SameId("缺失子文件预计算身份 == 目录枚举子项身份", expected, enumerated!.StorageId);

        await c.StorageFailsAsync(
            "非本地 IFolderRef 计算子文件身份明确 Unsupported",
            StorageError.Unsupported,
            () =>
            {
                StorageWriteLock.GetChildStorageId(new NonLocalFolderRef(), "x.xmp");
                return Task.CompletedTask;
            });
    }

    private static async Task CheckRatingServicePhysicalLockAsync(Checks c, string dir)
    {
        c.Section("EXIF-04 / STOR-09 RatingService 物理锁内复核与等待取消");
        Directory.CreateDirectory(dir);
        var rules = new[] { new PhotoFormatRule("jpg", "JPG", [".jpg"]) };

        // 1) 等锁期间外部新增 sidecar：锁内复核目标集合变化 -> 释放重试后覆盖新 sidecar 一起写。
        var photoPath = Path.Combine(dir, "retry-sidecar.jpg");
        File.Copy("Fixtures/jpeg/color-srgb.jpg", photoPath, overwrite: true);
        var sidecarPath = Path.Combine(dir, "retry-sidecar.xmp");
        var innerFile = new LocalFileRef(photoPath);
        var findCounter = new FindCounter();
        var wrappedFile = new CountingFileRef(innerFile, findCounter);
        var photo = new ImageFile(wrappedFile);
        var group = PhotoGroupMap.Build([photo], false, rules).GroupFor(photo)!;

        var outerLock = await StorageWriteLock.AcquireAsync([innerFile.StorageId]).ConfigureAwait(false);
        Task<RatingWriteResult> serviceTask;
        try
        {
            serviceTask = new RatingService().SetRatingAsync(group, 4, safeMode: true);
            await findCounter.FirstFindDone.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Task.Delay(150).ConfigureAwait(false);
            c.True("持有物理锁时 RatingService 等待且未动盘", !serviceTask.IsCompleted);

            await File.WriteAllBytesAsync(sidecarPath, SidecarPacket("5")).ConfigureAwait(false);
            c.True("首采后新增 sidecar，等待期间事务仍在等锁", !serviceTask.IsCompleted);
        }
        finally
        {
            outerLock.Dispose();
        }

        var result = await serviceTask.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        c.True("锁内复核发现目标集合变化后重试并成功 Applied",
            result.Outcome == RatingWriteOutcome.Applied,
            result.FailureReason ?? result.Outcome.ToString());
        c.True("重试发生了重新收集来源", findCounter.Count >= 3, $"实际 FindFileAsync 次数 {findCounter.Count}");
        c.Equal("内嵌来源写入 4 星",
            4,
            (await XmpRatingReader.ReadEmbeddedAsync(new LocalFileRef(photoPath))).ValueOrNull);
        c.Equal("新增 sidecar 一并写入 4 星",
            4,
            (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarPath))).Snapshot.ValueOrNull);

        // 2) 等待物理锁期间取消：返回 Canceled，不向上抛异常，零物理修改。
        var cancelPath = Path.Combine(dir, "cancel-lock.jpg");
        File.Copy("Fixtures/jpeg/color-srgb.jpg", cancelPath, overwrite: true);
        var cancelBytes = await File.ReadAllBytesAsync(cancelPath).ConfigureAwait(false);
        var cancelRef = new LocalFileRef(cancelPath);
        var cancelPhoto = new ImageFile(cancelRef);
        var cancelGroup = PhotoGroupMap.Build([cancelPhoto], false, rules).GroupFor(cancelPhoto)!;
        var holdLock = await StorageWriteLock.AcquireAsync([cancelRef.StorageId]).ConfigureAwait(false);
        using var cts = new CancellationTokenSource();
        try
        {
            var cancelTask = new RatingService().SetRatingAsync(
                cancelGroup, 5, safeMode: true, cancellationToken: cts.Token);
            await Task.Delay(200).ConfigureAwait(false);
            cts.Cancel();

            RatingWriteResult? canceled = null;
            Exception? thrown = null;
            try
            {
                canceled = await cancelTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                thrown = exception;
            }

            c.True("等待物理锁取消返回 Canceled 且不抛异常",
                thrown is null && canceled?.Outcome == RatingWriteOutcome.Canceled,
                thrown?.Message ?? canceled?.Outcome.ToString() ?? "null");
            c.Bytes("等待锁取消后文件字节不变", cancelBytes, await File.ReadAllBytesAsync(cancelPath));
        }
        finally
        {
            holdLock.Dispose();
        }
    }

    private static async Task CheckRatingSyncCreateAndCleanupAsync(Checks c, string dir)
    {
        c.Section("RSYNC-03 / STOR-09 RatingSyncExecutor 物理锁与新建清理");

        // 1) 新建后回读抛 I/O 异常：清理不复用故障 created 引用，经 folder.FindFileAsync 新句柄独立读字节后删除。
        {
            var workDir = Path.Combine(dir, "clean-read-throw");
            Directory.CreateDirectory(workDir);
            File.WriteAllBytes(Path.Combine(workDir, "clean-item.tif"), [1, 2, 3]);
            var sidecarPath = Path.Combine(workDir, "clean-item.xmp");
            TrackingFileRef? created = null;
            var folderHandles = new List<TrackingFileRef>();
            var folder = new HookFolderRef(
                new LocalFolderRef(workDir),
                file => created = new TrackingFileRef(
                    file,
                    _ => Task.FromException<Stream>(new IOException("模拟回读 I/O 失败"))),
                file =>
                {
                    var handle = new TrackingFileRef(file);
                    folderHandles.Add(handle);
                    return handle;
                });

            var plan = BuildSyncPlan(folder, "clean-item", 4, RatingSyncCellActionKind.CreateSidecar, RatingSyncConflictPolicy.OverwriteTarget, null);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);

            c.Equal("回读 I/O 失败项计为失败", 1, result.FailedCount);
            c.Equal("回读 I/O 失败不计新建成功", 0, result.CreatedSidecarCount);
            c.True("created.OpenRead 故障注入下仍删除本次新建文件", !File.Exists(sidecarPath), sidecarPath);
            c.True("清理不复用故障 created 引用读取或删除",
                created is { OpenReadCalls: 1, DeleteCalls: 0 },
                $"created Open={created?.OpenReadCalls}, Delete={created?.DeleteCalls}");
            c.True("清理由目录新句柄独立读取一次并删除一次",
                folderHandles is [{ OpenReadCalls: 1, DeleteCalls: 1 }],
                folderHandles.Count.ToString());
            c.Equal("失败后无残留 DiskWriteTracker 区间", 0, DiskWriteTracker.ActiveCount);
        }

        // 2) created 回读返回其它内容（真实磁盘字节正确）：独立目录句柄读真实字节确认是本次新建仍删除。
        {
            var workDir = Path.Combine(dir, "clean-value-mismatch");
            Directory.CreateDirectory(workDir);
            File.WriteAllBytes(Path.Combine(workDir, "mismatch.tif"), [1, 2, 3]);
            var sidecarPath = Path.Combine(workDir, "mismatch.xmp");
            var wrongBytes = MinimalXmpSidecarBuilder.BuildBytes(5);
            TrackingFileRef? created = null;
            var folder = new HookFolderRef(
                new LocalFolderRef(workDir),
                file => created = new TrackingFileRef(file, _ => Task.FromResult<Stream>(new MemoryStream(wrongBytes))));

            var plan = BuildSyncPlan(folder, "mismatch", 4, RatingSyncCellActionKind.CreateSidecarFallback, RatingSyncConflictPolicy.OverwriteTarget, null);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);

            c.True("created 回读值不符但新句柄核实磁盘为本内容后删除",
                result.FailedCount == 1 && result.SucceededCount == 0 && !File.Exists(sidecarPath)
                && created is { DeleteCalls: 0 },
                $"Failed={result.FailedCount}, Exists={File.Exists(sidecarPath)}");
        }

        // 3) 新建后回读失败，但磁盘内容已被外部替代：不删除外部替代物。
        {
            var workDir = Path.Combine(dir, "preserve-replacement");
            Directory.CreateDirectory(workDir);
            File.WriteAllBytes(Path.Combine(workDir, "external.tif"), [1, 2, 3]);
            var sidecarPath = Path.Combine(workDir, "external.xmp");
            byte[] replacement = Encoding.UTF8.GetBytes("<external-replacement>different length content</external-replacement>");
            TrackingFileRef? created = null;
            var folderHandles = new List<TrackingFileRef>();
            var folder = new HookFolderRef(
                new LocalFolderRef(workDir),
                file => created = new TrackingFileRef(file, _ =>
                {
                    File.WriteAllBytes(sidecarPath, replacement);
                    File.SetLastWriteTimeUtc(sidecarPath, DateTime.UtcNow.AddSeconds(15));
                    return Task.FromException<Stream>(new IOException("模拟外部替代后回读失败"));
                }),
                file =>
                {
                    var handle = new TrackingFileRef(file);
                    folderHandles.Add(handle);
                    return handle;
                });

            var plan = BuildSyncPlan(folder, "external", 4, RatingSyncCellActionKind.CreateSidecar, RatingSyncConflictPolicy.OverwriteTarget, null);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);

            c.True("外部替代后回读失败报告失败且未调用 DeleteAsync",
                result.FailedCount == 1 && created is { DeleteCalls: 0 } && folderHandles.All(h => h.DeleteCalls == 0),
                $"DeleteCalls={created?.DeleteCalls}, folderDeletes={folderHandles.Sum(h => h.DeleteCalls)}");
            c.True("外部替代文件保留且字节未被改动",
                File.Exists(sidecarPath) && (await File.ReadAllBytesAsync(sidecarPath)).AsSpan().SequenceEqual(replacement));
        }

        // 3b) 外部替换内容但伪装 revision（大小与 mtime 与新建时完全一致）：revision 检查通过仍因内容不同不删除。
        {
            var workDir = Path.Combine(dir, "preserve-spoofed-revision");
            Directory.CreateDirectory(workDir);
            File.WriteAllBytes(Path.Combine(workDir, "spoofed.tif"), [1, 2, 3]);
            var sidecarPath = Path.Combine(workDir, "spoofed.xmp");
            var expectedBytes = MinimalXmpSidecarBuilder.BuildBytes(4);
            var spoofedBytes = Encoding.UTF8.GetBytes(
                Encoding.UTF8.GetString(expectedBytes).Replace("Rating=\"4\"", "Rating=\"5\"", StringComparison.Ordinal));
            TrackingFileRef? created = null;
            var folderHandles = new List<TrackingFileRef>();
            var folder = new HookFolderRef(
                new LocalFolderRef(workDir),
                file => created = new TrackingFileRef(file, self =>
                {
                    // 执行器在 OpenRead 前刚读过一次 GetBasicPropertiesAsync，FirstReadRevision 即其创建的 createdRevision。
                    var captured = self.FirstReadRevision!.Value;
                    File.WriteAllBytes(sidecarPath, spoofedBytes);
                    File.SetLastWriteTimeUtc(sidecarPath, captured.LastModified!.Value.UtcDateTime);
                    return Task.FromException<Stream>(new IOException("模拟回读 I/O 失败触发清理"));
                }),
                file =>
                {
                    var handle = new TrackingFileRef(file);
                    folderHandles.Add(handle);
                    return handle;
                });

            var plan = BuildSyncPlan(folder, "spoofed", 4, RatingSyncCellActionKind.CreateSidecar, RatingSyncConflictPolicy.OverwriteTarget, null);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);

            var afterProps = await new LocalFileRef(sidecarPath).GetBasicPropertiesAsync(CancellationToken.None);
            c.True("伪装后的磁盘修订确实与新建修订严格匹配（前置确认测试有效）",
                created?.FirstReadRevision is { } captured && afterProps.Revision is { } actual && captured.Matches(actual));
            c.True("revision 伪装一致但内容不同绝不删除",
                result.FailedCount == 1
                && File.Exists(sidecarPath)
                && (await File.ReadAllBytesAsync(sidecarPath)).AsSpan().SequenceEqual(spoofedBytes)
                && created is { DeleteCalls: 0 }
                && folderHandles.All(h => h.DeleteCalls == 0));
        }

        // 4) 新建在本地预期子文件 ID 上等待物理锁：锁外不建文件，释放后成功；等待中取消则 Canceled。
        {
            var workDir = Path.Combine(dir, "create-wait-lock");
            Directory.CreateDirectory(workDir);
            var innerFolder = new LocalFolderRef(workDir);
            var sidecarName = "locked-create.xmp";
            var sidecarPath = Path.Combine(workDir, sidecarName);
            var expectedId = StorageWriteLock.GetChildStorageId(innerFolder, sidecarName);

            var plan = BuildSyncPlan(innerFolder, "locked-create", 4, RatingSyncCellActionKind.CreateSidecar, RatingSyncConflictPolicy.OverwriteTarget, null);
            var held = await StorageWriteLock.AcquireAsync([expectedId]).ConfigureAwait(false);
            Task<RatingSyncExecutionResult> running;
            try
            {
                running = RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
                await Task.Delay(200).ConfigureAwait(false);
                c.True("他人持有预期子文件锁时新建同步保持阻塞", !running.IsCompleted && !File.Exists(sidecarPath));
                c.Equal("等待物理锁不计入物理写盘区间", 0, DiskWriteTracker.ActiveCount);
            }
            finally
            {
                held.Dispose();
            }

            var completed = await running.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            c.True("释放预期子文件锁后新建成功", completed.SucceededCount == 1 && completed.CreatedSidecarCount == 1);
            c.Equal("新建 sidecar 回读为 4 星",
                4,
                (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarPath))).Snapshot.ValueOrNull);
            var expectedCreatedId = LocalStorageIdentity.FromLocalPath(sidecarPath);
            c.True("新建成功后受影响集合含新建 sidecar",
                completed.AffectedFileIds.Contains(expectedCreatedId.Value));

            // 同一键取消等待：文件尚未创建则保持不存在并返回 Canceled。
            var cancelFolderDir = Path.Combine(workDir, "cancel-sub");
            Directory.CreateDirectory(cancelFolderDir);
            var cancelInner = new LocalFolderRef(cancelFolderDir);
            var cancelId = StorageWriteLock.GetChildStorageId(cancelInner, "never.xmp");
            var cancelPlan = BuildSyncPlan(cancelInner, "never", 4, RatingSyncCellActionKind.CreateSidecarFallback, RatingSyncConflictPolicy.OverwriteTarget, null);
            var holdCancel = await StorageWriteLock.AcquireAsync([cancelId]).ConfigureAwait(false);
            using var cts = new CancellationTokenSource();
            try
            {
                var cancelTask = RatingSyncExecutor.ExecuteAsync(cancelPlan, safeMode: true, cancellationToken: cts.Token);
                await Task.Delay(150).ConfigureAwait(false);
                cts.Cancel();
                var canceled = await cancelTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                c.True("新建等锁取消返回 Canceled 且不建文件",
                    canceled.CanceledCount == 1 && !File.Exists(Path.Combine(cancelFolderDir, "never.xmp")));
            }
            finally
            {
                holdCancel.Dispose();
            }
        }

        // 5) 锁内 FindFileAsync 复查已存在 sidecar：按冲突策略原位更新或冲突，保留其它元数据。
        {
            var updateDir = Path.Combine(dir, "existing-update");
            Directory.CreateDirectory(updateDir);
            var innerFolder = new LocalFolderRef(updateDir);
            var sidecarPath = Path.Combine(updateDir, "appeared.xmp");
            await innerFolder.CreateFileWithContentAsync(
                "appeared.xmp",
                (stream, token) => stream.WriteAsync(SidecarPacket("2", withTitle: true), token).AsTask());

            var overwritePlan = BuildSyncPlan(innerFolder, "appeared", 4, RatingSyncCellActionKind.CreateSidecar, RatingSyncConflictPolicy.OverwriteTarget, null);
            var updated = await RatingSyncExecutor.ExecuteAsync(overwritePlan, safeMode: true);
            var updatedBytes = await File.ReadAllBytesAsync(sidecarPath);
            c.True("锁内发现已存在 sidecar 时按 OverwriteTarget 原位更新",
                updated.SucceededCount == 1 && updated.CreatedSidecarCount == 0
                && (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarPath))).Snapshot.ValueOrNull == 4);
            c.True("原位更新保留 sidecar 其它元数据标记",
                updatedBytes.AsSpan().IndexOf("MarkerTitle"u8.ToArray()) >= 0);

            var fillDir = Path.Combine(dir, "existing-conflict");
            Directory.CreateDirectory(fillDir);
            var fillFolder = new LocalFolderRef(fillDir);
            var conflictPath = Path.Combine(fillDir, "appeared.xmp");
            var originalBytes = SidecarPacket("2", withTitle: true);
            await fillFolder.CreateFileWithContentAsync(
                "appeared.xmp",
                (stream, token) => stream.WriteAsync(originalBytes, token).AsTask());

            var fillPlan = BuildSyncPlan(fillFolder, "appeared", 4, RatingSyncCellActionKind.CreateSidecar, RatingSyncConflictPolicy.FillMissingOnly, null);
            var conflict = await RatingSyncExecutor.ExecuteAsync(fillPlan, safeMode: true);
            c.True("FillMissingOnly 遇非补缺值冲突且不改写已有 sidecar",
                conflict.FailedCount == 1
                && (await File.ReadAllBytesAsync(conflictPath)).AsSpan().SequenceEqual(originalBytes));
        }

        // 6) 已有 sidecar 写：在 Prepare/Commit 前取得 sidecar.StorageId 物理锁。
        {
            var writeDir = Path.Combine(dir, "existing-sidecar-lock");
            Directory.CreateDirectory(writeDir);
            var innerFolder = new LocalFolderRef(writeDir);
            var sidecarPath = Path.Combine(writeDir, "present.xmp");
            await innerFolder.CreateFileWithContentAsync(
                "present.xmp",
                (stream, token) => stream.WriteAsync(MinimalXmpSidecarBuilder.BuildBytes(1), token).AsTask());
            var sidecarFile = new LocalFileRef(sidecarPath);

            var plan = BuildSyncPlan(innerFolder, "present", 4, RatingSyncCellActionKind.WriteSidecar, RatingSyncConflictPolicy.OverwriteTarget, sidecarFile);
            var held = await StorageWriteLock.AcquireAsync([sidecarFile.StorageId]).ConfigureAwait(false);
            Task<RatingSyncExecutionResult> running;
            try
            {
                running = RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
                await Task.Delay(200).ConfigureAwait(false);
                c.True("已有 sidecar 被持锁时同步在写前等待",
                    !running.IsCompleted
                    && (await RatingSourceReader.ReadSidecarAsync(sidecarFile)).Snapshot.ValueOrNull == 1);
            }
            finally
            {
                held.Dispose();
            }

            var result = await running.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            c.True("释放后已有 sidecar 原位写成功",
                result.SucceededCount == 1
                && (await RatingSourceReader.ReadSidecarAsync(sidecarFile)).Snapshot.ValueOrNull == 4);
        }
    }

    private static RatingSyncPlan BuildSyncPlan(
        IFolderRef folder,
        string stem,
        int target,
        RatingSyncCellActionKind action,
        RatingSyncConflictPolicy policy,
        IFileRef? existingSidecar)
    {
        var scope = new RatingSyncScope(
            folder.StorageId.Value,
            RatingSyncScopeKind.Folder,
            folder.Name,
            folder.Name,
            folder,
            IsCurrentMainFolder: false,
            CanRemove: true,
            folder.Profile);
        var column = new RatingSyncColumn(
            "col-" + stem,
            scope.Id,
            scope.Name,
            RatingSyncColumnKind.SidecarXmp,
            FormatTag: null,
            "XMP",
            IsWritable: true,
            HasExistingItems: existingSidecar != null);
        var cell = new RatingSyncCell(
            column.Id,
            scope.Id,
            RatingSyncColumnKind.SidecarXmp,
            Exists: existingSidecar != null,
            File: existingSidecar,
            Folder: folder,
            PreferredSidecarStem: stem,
            Snapshot: XmpRatingSnapshot.Missing(XmpRatingSource.Sidecar),
            HasCanonicalXmpPacket: false,
            NoEmbeddedXmpPacket: false,
            IsWritable: true,
            DiagnosticDetail: null);
        var row = new RatingSyncRow(
            "row-" + stem,
            AssetId: null,
            new PhotoIdentityProbe(),
            RatingSyncRowMatchKind.UniqueMatched,
            stem + ".tif",
            CaptureWallTime: null,
            new Dictionary<string, RatingSyncCell>(StringComparer.Ordinal) { [column.Id] = cell },
            new Dictionary<string, string>(StringComparer.Ordinal) { [scope.Id] = stem });
        var workspace = new RatingSyncWorkspace([scope], [column], [row], DateTime.UtcNow);
        var planned = new RatingSyncPlannedCell(
            row.RowId, column.Id, action, target, cell.Snapshot, string.Empty, Detail: null, IsExecutable: true);
        return new RatingSyncPlan(
            workspace,
            new RatingSyncPlanOptions(null, new HashSet<string>([column.Id], StringComparer.Ordinal), policy, AllowCreateSidecar: true),
            [column],
            new Dictionary<(string RowId, string ColumnId), RatingSyncPlannedCell> { [(row.RowId, column.Id)] = planned },
            new RatingSyncPlanSummary(0, 1, 0, 0, 0, 0, 1));
    }

    private static byte[] SidecarPacket(string rating, bool withTitle = false)
    {
        string description = "<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\""
            + rating + "\">"
            + (withTitle
                ? "<dc:title xmlns:dc=\"http://purl.org/dc/elements/1.1/\">MarkerTitle</dc:title>"
                : string.Empty)
            + "</rdf:Description>";
        var text = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + description
            + "</rdf:RDF></x:xmpmeta>"
            + new string(' ', 4096);
        return Encoding.UTF8.GetBytes(text);
    }

    private sealed class FindCounter
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public TaskCompletionSource FirstFindDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Increment() => Interlocked.Increment(ref _count);
    }

    private sealed class CountingFileRef(LocalFileRef inner, FindCounter counter) : IFileRef
    {
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => inner.OpenReadAsync(cancellationToken);
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) => inner.GetBasicPropertiesAsync(cancellationToken);
        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() => inner.TryGetEnumeratedBasicProperties();

        public async Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) =>
            await inner.GetParentAsync(cancellationToken).ConfigureAwait(false) is { } parent
                ? new CountingFolderRef(parent, counter)
                : null;

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(StorageAccessMode mode, CancellationToken cancellationToken = default) => inner.OpenRandomAccessAsync(mode, cancellationToken);
        public Task AtomicWriteAsync(Func<Stream, CancellationToken, Task> writeAsync, StorageRevision? expectedRevision = null, CancellationToken cancellationToken = default) => inner.AtomicWriteAsync(writeAsync, expectedRevision, cancellationToken);
        public Task DeleteAsync(CancellationToken cancellationToken = default) => inner.DeleteAsync(cancellationToken);
    }

    private sealed class CountingFolderRef(IFolderRef inner, FindCounter counter) : IFolderRef
    {
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public IAsyncEnumerable<IStorageItemRef> GetItemsAsync(CancellationToken cancellationToken = default) => inner.GetItemsAsync(cancellationToken);
        public Task CheckAccessAsync(CancellationToken cancellationToken = default) => inner.CheckAccessAsync(cancellationToken);

        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
        {
            counter.Increment();
            counter.FirstFindDone.TrySetResult();
            return inner.FindFileAsync(name, cancellationToken);
        }

        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default) => inner.CreateFileAsync(name, cancellationToken);
        public Task<IFileRef> CreateFileWithContentAsync(string name, Func<Stream, CancellationToken, Task> writeAsync, CancellationToken cancellationToken = default) => inner.CreateFileWithContentAsync(name, writeAsync, cancellationToken);
    }

    private sealed class NonLocalFolderRef : IFolderRef
    {
        public string Name => "non-local";
        public Uri Path => new("content://com.example.photos/tree/1");
        public StorageItemId StorageId => StorageItemId.FromUri(Path);
        public string? TryGetLocalPath() => null;
        public IAsyncEnumerable<IStorageItemRef> GetItemsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
            => Task.FromResult<IFileRef?>(null);
    }

    private sealed class HookFolderRef(
        IFolderRef inner,
        Func<IFileRef, IFileRef> wrapCreated,
        Func<IFileRef, IFileRef>? wrapFound = null) : IFolderRef
    {
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public IAsyncEnumerable<IStorageItemRef> GetItemsAsync(CancellationToken cancellationToken = default) => inner.GetItemsAsync(cancellationToken);
        public Task CheckAccessAsync(CancellationToken cancellationToken = default) => inner.CheckAccessAsync(cancellationToken);

        public async Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
        {
            var found = await inner.FindFileAsync(name, cancellationToken).ConfigureAwait(false);
            return found is not null && wrapFound is not null ? wrapFound(found) : found;
        }

        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default) => inner.CreateFileAsync(name, cancellationToken);

        public async Task<IFileRef> CreateFileWithContentAsync(
            string name,
            Func<Stream, CancellationToken, Task> writeAsync,
            CancellationToken cancellationToken = default) =>
            wrapCreated(await inner.CreateFileWithContentAsync(name, writeAsync, cancellationToken).ConfigureAwait(false));
    }

    private sealed class TrackingFileRef(
        IFileRef inner,
        Func<TrackingFileRef, Task<Stream>>? openRead = null) : IFileRef
    {
        public int DeleteCalls;
        public int OpenReadCalls;
        public StorageRevision? FirstReadRevision;

        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref OpenReadCalls);
            return openRead is not null ? openRead(this) : inner.OpenReadAsync(cancellationToken);
        }

        public async Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
        {
            var properties = await inner.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
            if (FirstReadRevision is null) FirstReadRevision = properties.Revision;
            return properties;
        }
        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() => inner.TryGetEnumeratedBasicProperties();
        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) => inner.GetParentAsync(cancellationToken);
        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(StorageAccessMode mode, CancellationToken cancellationToken = default) => inner.OpenRandomAccessAsync(mode, cancellationToken);
        public Task AtomicWriteAsync(Func<Stream, CancellationToken, Task> writeAsync, StorageRevision? expectedRevision = null, CancellationToken cancellationToken = default) => inner.AtomicWriteAsync(writeAsync, expectedRevision, cancellationToken);

        public Task DeleteAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref DeleteCalls);
            return inner.DeleteAsync(cancellationToken);
        }
    }
}
