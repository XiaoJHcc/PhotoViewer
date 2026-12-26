using System.Runtime.CompilerServices;
using System.Text;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>原子写：新建/替换、revision 校验、writer 失败与取消时的原文件保全和临时文件清理。</summary>
internal static class AtomicWriteChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("LocalFileRef.AtomicWriteAsync");
        var errorCodeProbe = new StorageException(StorageError.ObjectGone, "probe");
        c.Equal("StorageException 记录 pv.error_code 语义错误码",
            "ObjectGone", errorCodeProbe.Data["pv.error_code"]?.ToString());

        var directory = Path.Combine(root, "atomic");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "target.txt");
        var file = new LocalFileRef(path);
        var siblingPath = Path.Combine(directory, "sibling.txt");
        File.WriteAllText(siblingPath, "sibling");

        var first = Encoding.UTF8.GetBytes("hello atomic");
        var writerCalls = 0;
        await file.AtomicWriteAsync(async (stream, token) =>
        {
            writerCalls++;
            await stream.WriteAsync(first, token);
        });
        c.Equal("新文件 writer 调用一次", 1, writerCalls);
        c.Bytes("新文件内容", first, File.ReadAllBytes(path));
        c.NoTempArtifacts("新文件无 .tmp/.bak 残留", directory);

        var replacement = Encoding.UTF8.GetBytes("replaced content");
        await file.AtomicWriteAsync(async (stream, token) => await stream.WriteAsync(replacement, token));
        c.Bytes("替换旧文件内容", replacement, File.ReadAllBytes(path));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await file.AtomicWriteAsync(async (stream, token) => await stream.WriteAsync(replacement, token));
            c.Equal("原子替换保留 Unix 权限",
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(path));
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        c.NoTempArtifacts("替换旧文件无 .tmp/.bak 残留", directory);
        c.Equal("同目录其它文件不受影响", "sibling", File.ReadAllText(siblingPath));

        var current = await file.GetBasicPropertiesAsync();
        var versioned = Encoding.UTF8.GetBytes("matched revision");
        await file.AtomicWriteAsync(
            async (stream, token) => await stream.WriteAsync(versioned, token),
            current.Revision);
        c.Bytes("expectedRevision 匹配时写入成功", versioned, File.ReadAllBytes(path));

        var beforeMismatch = File.ReadAllBytes(path);
        var staleSize = new StorageRevision(beforeMismatch.Length + 1, null);
        var mismatchWriterCalled = false;
        await c.StorageFailsAsync("expectedRevision 尺寸不匹配抛 ChangedExternally",
            StorageError.ChangedExternally,
            () => file.AtomicWriteAsync(
                (_, _) =>
                {
                    mismatchWriterCalled = true;
                    return Task.CompletedTask;
                },
                staleSize));
        c.True("revision 不匹配时不调用 writer", !mismatchWriterCalled);
        c.Bytes("revision 不匹配时原字节不变", beforeMismatch, File.ReadAllBytes(path));
        c.NoTempArtifacts("revision 不匹配无 .tmp/.bak 残留", directory);

        var props = await file.GetBasicPropertiesAsync();
        var revision = props.Revision!.Value;
        var staleTime = new StorageRevision(
            revision.Size,
            revision.LastModified!.Value.AddSeconds(-5));
        await c.StorageFailsAsync("expectedRevision 时间不匹配抛 ChangedExternally",
            StorageError.ChangedExternally,
            () => file.AtomicWriteAsync(async (stream, token) => await stream.WriteAsync(first, token), staleTime));
        c.Bytes("时间不匹配时原字节不变", beforeMismatch, File.ReadAllBytes(path));
        c.NoTempArtifacts("时间不匹配无 .tmp/.bak 残留", directory);

        var absentPath = Path.Combine(directory, "absent.txt");
        var absent = new LocalFileRef(absentPath);
        await c.StorageFailsAsync("expectedRevision 指向缺失文件抛 ObjectGone",
            StorageError.ObjectGone,
            () => absent.AtomicWriteAsync(
                async (stream, token) => await stream.WriteAsync(first, token),
                new StorageRevision(1, null)));
        c.True("revision 失配时不创建目标文件", !File.Exists(absentPath), "出现 " + absentPath);
        c.NoTempArtifacts("缺失文件失配无 .tmp/.bak 残留", directory);

        var beforeWriterFailure = File.ReadAllBytes(path);
        await c.StorageFailsAsync("writer 抛错映射为 StorageException(IoError)",
            StorageError.IoError,
            () => file.AtomicWriteAsync((_, _) => throw new InvalidOperationException("模拟写失败")));
        c.Bytes("writer 抛错后原字节不变", beforeWriterFailure, File.ReadAllBytes(path));
        c.NoTempArtifacts("writer 抛错后无 .tmp/.bak 残留", directory);

        await c.StorageFailsAsync("writer 抛 StorageException 原样透出",
            StorageError.AccessDenied,
            () => file.AtomicWriteAsync((_, _) => throw new StorageException(StorageError.AccessDenied, "模拟拒绝")));
        c.Bytes("writer 抛 StorageException 后原字节不变", beforeWriterFailure, File.ReadAllBytes(path));
        c.NoTempArtifacts("writer 抛 StorageException 后无 .tmp/.bak 残留", directory);

        using var cts = new CancellationTokenSource();
        await c.ThrowsAssignableAsync<OperationCanceledException>(
            "writer 中途取消抛 OperationCanceledException",
            () => file.AtomicWriteAsync(
                async (stream, token) =>
                {
                    await stream.WriteAsync(first, token);
                    cts.Cancel();
                },
                cancellationToken: cts.Token));
        c.Bytes("中途取消后原字节不变", beforeWriterFailure, File.ReadAllBytes(path));
        c.NoTempArtifacts("中途取消后无 .tmp/.bak 残留", directory);

        await c.ThrowsAssignableAsync<OperationCanceledException>(
            "预取消令牌抛 OperationCanceledException",
            () => file.AtomicWriteAsync(
                async (stream, token) => await stream.WriteAsync(first, token),
                cancellationToken: new CancellationToken(canceled: true)));
        c.Bytes("预取消后原字节不变", beforeWriterFailure, File.ReadAllBytes(path));
        c.NoTempArtifacts("预取消后无 .tmp/.bak 残留", directory);

        await CheckAtomicCreateCapabilityAsync(c, directory);
    }

    /// <summary>
    /// 原子新建能力为显式独立声明，不得由 CreateChild/AtomicReplace 推导；
    /// 默认目录实现不创建可见空文件，本地目录以临时文件 + 原子改名落位。
    /// </summary>
    private static async Task CheckAtomicCreateCapabilityAsync(Checks c, string root)
    {
        c.Section("AtomicCreate 显式能力与不支持原子新建目录拒绝");
        c.Equal("本地能力 AtomicCreate 为 Supported",
            StorageCapability.Supported, StorageCapabilities.Local.AtomicCreate);
        c.Equal("默认能力 AtomicCreate 为 Unknown",
            StorageCapability.Unknown, default(StorageCapabilities).AtomicCreate);
        var createAndReplace = new StorageCapabilities
        {
            CreateChild = StorageCapability.Supported,
            AtomicReplace = StorageCapability.Supported,
        };
        c.Equal("仅声明 CreateChild 与 AtomicReplace 时 AtomicCreate 保持 Unknown",
            StorageCapability.Unknown, createAndReplace.AtomicCreate);
        var explicitUnsupported = new StorageCapabilities
        {
            CreateChild = StorageCapability.Supported,
            AtomicReplace = StorageCapability.Supported,
            AtomicCreate = StorageCapability.Unsupported,
        };
        c.Equal("显式声明 AtomicCreate 为 Unsupported 时不被自动推导覆盖",
            StorageCapability.Unsupported, explicitUnsupported.AtomicCreate);

        var folders = new (string Name, MockFolderRef Folder, StorageCapability Expected)[]
        {
            (
                "SAF 不支持原子新建",
                new MockFolderRef(
                    "mock-saf",
                    new StorageCapabilities
                    {
                        RandomAccessWrite = StorageCapability.Unsupported,
                        AtomicReplace = StorageCapability.Unsupported,
                        CreateChild = StorageCapability.Supported,
                        AtomicCreate = StorageCapability.Unsupported,
                        Delete = StorageCapability.Supported,
                        PersistAccess = StorageCapability.Unsupported,
                    }),
                StorageCapability.Unsupported),
            (
                "默认能力目录原子新建未知",
                new MockFolderRef("mock-default", default),
                StorageCapability.Unknown),
            (
                "CreateChild+AtomicReplace 目录原子新建未知",
                new MockFolderRef("mock-create-replace", createAndReplace),
                StorageCapability.Unknown),
        };

        foreach (var (name, folder, expected) in folders)
        {
            c.Equal($"{name}：AtomicCreate 为 {expected}", expected, folder.Capabilities.AtomicCreate);
            await c.StorageFailsAsync($"{name}：CreateFileWithContentAsync 抛 Unsupported",
                StorageError.Unsupported,
                () => ((IFolderRef)folder).CreateFileWithContentAsync(
                    "target.xmp",
                    (stream, token) => stream.WriteAsync(new byte[] { 1, 2, 3 }, token).AsTask()));
            c.Equal($"{name}：拒绝发生在查找子文件前", 0, folder.FindFileCalls);
            c.Equal($"{name}：拒绝发生在创建可见空文件前", 0, folder.CreateFileCalls);
            c.Equal($"{name}：未产生任何可见空文件", 0, folder.VisibleFiles.Count);

            var sidecarPlan = BuildCreateSidecarPlanCell(folder);
            c.Equal($"{name}：CreateSidecar 规划为 UnsupportedReadOnly",
                RatingSyncCellActionKind.UnsupportedReadOnly, sidecarPlan?.Action);
            c.True($"{name}：CreateSidecar 不可执行", sidecarPlan?.IsExecutable == false);

            var embeddedPlan = BuildCreateSidecarPlanCell(folder, viaEmbeddedFallback: true);
            c.Equal($"{name}：内嵌列回退新建 sidecar 规划为 UnsupportedReadOnly",
                RatingSyncCellActionKind.UnsupportedReadOnly, embeddedPlan?.Action);
            c.True($"{name}：内嵌列回退新建 sidecar 不可执行", embeddedPlan?.IsExecutable == false);
        }

        var localDir = Path.Combine(root, "atomic-create");
        Directory.CreateDirectory(localDir);
        var localFolder = new LocalFolderRef(localDir);
        var payload = Encoding.UTF8.GetBytes("atomic create content");
        var targetPath = Path.Combine(localDir, "created.xmp");
        var created = await localFolder.CreateFileWithContentAsync(
            "created.xmp",
            async (stream, token) => await stream.WriteAsync(payload, token));
        c.Equal("LocalFolderRef 原子新建返回目标名", "created.xmp", created.Name);
        c.Bytes("LocalFolderRef 原子新建内容落位", payload, File.ReadAllBytes(targetPath));
        c.NoTempArtifacts("LocalFolderRef 原子新建无 .tmp/.bak 残留", localDir);

        await c.StorageFailsAsync("LocalFolderRef 原子新建目标已存在抛 ChangedExternally",
            StorageError.ChangedExternally,
            () => localFolder.CreateFileWithContentAsync(
                "created.xmp",
                async (stream, token) => await stream.WriteAsync(payload, token)));
        c.Bytes("LocalFolderRef 原子新建拒绝覆盖已有内容", payload, File.ReadAllBytes(targetPath));

        var failedPath = Path.Combine(localDir, "failed.xmp");
        await c.StorageFailsAsync("LocalFolderRef 原子新建 writer 抛错映射为 StorageException(IoError)",
            StorageError.IoError,
            () => localFolder.CreateFileWithContentAsync(
                "failed.xmp",
                (_, _) => throw new InvalidOperationException("模拟新建写失败")));
        c.True("LocalFolderRef 原子新建 writer 失败时不出现可见目标文件",
            !File.Exists(failedPath), "出现 " + failedPath);
        c.NoTempArtifacts("LocalFolderRef 原子新建 writer 失败后无 .tmp/.bak 残留", localDir);
    }

    private static RatingSyncPlannedCell? BuildCreateSidecarPlanCell(
        IFolderRef folder,
        bool viaEmbeddedFallback = false)
    {
        var databaseColumn = new RatingSyncColumn(
            RatingSyncScope.DatabaseColumnId,
            RatingSyncScope.DatabaseScopeId,
            "DB",
            RatingSyncColumnKind.Database,
            FormatTag: null,
            HeaderTitle: "DB",
            IsWritable: true,
            HasExistingItems: true);
        var xmpColumn = new RatingSyncColumn(
            "mock:xmp",
            "mock",
            "mock",
            RatingSyncColumnKind.SidecarXmp,
            FormatTag: "XMP",
            HeaderTitle: "XMP",
            IsWritable: true,
            HasExistingItems: false);
        var embeddedColumn = viaEmbeddedFallback
            ? new RatingSyncColumn(
                "mock:tif",
                "mock",
                "mock",
                RatingSyncColumnKind.EmbeddedFormat,
                FormatTag: "TIF",
                HeaderTitle: "TIF",
                IsWritable: true,
                HasExistingItems: true)
            : null;
        var databaseCell = new RatingSyncCell(
            databaseColumn.Id,
            databaseColumn.ScopeId,
            RatingSyncColumnKind.Database,
            Exists: true,
            File: null,
            Folder: null,
            PreferredSidecarStem: null,
            Snapshot: new XmpRatingSnapshot(XmpRatingState.Rated, 4, XmpRatingSource.Database),
            HasCanonicalXmpPacket: false,
            NoEmbeddedXmpPacket: false,
            IsWritable: true,
            DiagnosticDetail: null);
        var xmpCell = new RatingSyncCell(
            xmpColumn.Id,
            "mock",
            RatingSyncColumnKind.SidecarXmp,
            Exists: false,
            File: null,
            Folder: folder,
            PreferredSidecarStem: "photo",
            Snapshot: XmpRatingSnapshot.Missing(XmpRatingSource.Sidecar),
            HasCanonicalXmpPacket: false,
            NoEmbeddedXmpPacket: false,
            IsWritable: true,
            DiagnosticDetail: null);
        var cells = new Dictionary<string, RatingSyncCell>(StringComparer.Ordinal)
        {
            [databaseColumn.Id] = databaseCell,
            [xmpColumn.Id] = xmpCell,
        };
        var columns = new List<RatingSyncColumn> { databaseColumn, xmpColumn };
        var targetColumnIds = new HashSet<string>(StringComparer.Ordinal) { xmpColumn.Id };
        if (embeddedColumn is not null)
        {
            cells[embeddedColumn.Id] = new RatingSyncCell(
                embeddedColumn.Id,
                "mock",
                RatingSyncColumnKind.EmbeddedFormat,
                Exists: true,
                File: null,
                Folder: folder,
                PreferredSidecarStem: "photo",
                Snapshot: XmpRatingSnapshot.Missing(XmpRatingSource.Embedded),
                HasCanonicalXmpPacket: false,
                NoEmbeddedXmpPacket: true,
                IsWritable: true,
                DiagnosticDetail: null);
            columns.Add(embeddedColumn);
            targetColumnIds.Add(embeddedColumn.Id);
        }

        var identity = new PhotoIdentityProbe(
            captureWallTime: new DateTime(2027, 1, 1, 0, 0, 0),
            cameraModel: "ILCE-7CM2");
        var row = new RatingSyncRow(
            "file:mock",
            null,
            identity,
            RatingSyncRowMatchKind.UniqueMatched,
            embeddedColumn is null ? "photo.jpg" : "photo.tif",
            null,
            cells,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["mock"] = "photo" });
        var workspace = new RatingSyncWorkspace(
            new[]
            {
                new RatingSyncScope(
                    RatingSyncScope.DatabaseScopeId,
                    RatingSyncScopeKind.Database,
                    "DB",
                    "DB",
                    Folder: null,
                    IsCurrentMainFolder: false,
                    CanRemove: false,
                    Profile: StorageProfile.LocalFast),
                new RatingSyncScope(
                    "mock",
                    RatingSyncScopeKind.Folder,
                    "mock",
                    "mock",
                    Folder: folder,
                    IsCurrentMainFolder: false,
                    CanRemove: true,
                    Profile: StorageProfile.LocalFast),
            },
            columns,
            new[] { row },
            DateTime.UtcNow);
        var plan = RatingSyncPlanner.BuildPlan(
            workspace,
            new RatingSyncPlanOptions(
                databaseColumn.Id,
                targetColumnIds,
                RatingSyncConflictPolicy.FillMissingOnly,
                AllowCreateSidecar: true));
        return plan.GetCellPlan(row.RowId, (embeddedColumn ?? xmpColumn).Id);
    }

    /// <summary>可配置能力声明的模拟目录：统计查找/建文件调用并记录任何可见空文件创建尝试。</summary>
    private sealed class MockFolderRef : IFolderRef
    {
        private readonly StorageCapabilities _capabilities;

        public MockFolderRef(string key, StorageCapabilities capabilities)
        {
            _capabilities = capabilities;
            StorageId = StorageItemId.FromProvider("mock", key);
        }

        public string Name => "mock";
        public Uri Path => new("mock://folder/");
        public StorageItemId StorageId { get; }
        public StorageCapabilities Capabilities => _capabilities;
        public StorageProfile Profile => StorageProfile.LocalFast;
        public string? TryGetLocalPath() => null;
        public int FindFileCalls { get; private set; }
        public int CreateFileCalls { get; private set; }
        public List<string> VisibleFiles { get; } = [];

        public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield break;
        }

        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
        {
            FindFileCalls++;
            return Task.FromResult<IFileRef?>(null);
        }

        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default)
        {
            CreateFileCalls++;
            VisibleFiles.Add(name);
            throw new InvalidOperationException("不应创建可见空文件");
        }
    }
}
