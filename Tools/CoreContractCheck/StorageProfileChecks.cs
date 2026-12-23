using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 存储画像与修订容差：四档默认值、IStorageItemRef 默认画像、本地探测器只探测一次并被子项继承、
/// 枚举属性快照、FileSystemEnumerable 身份与符号链接，以及 2 秒时间容差（大小仍精确）。
/// </summary>
internal static class StorageProfileChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("StorageProfile");
        VerifyDefaults(c);
        VerifyRevisionTolerance(c);
        await VerifyLocalDetectionAsync(c, root);
        await VerifyEnumerationSnapshotAsync(c, root);
        await VerifyDirectoryLinkRootAsync(c, root);
        await VerifyLargeEnumerationAsync(c, root);
        await VerifyEmbeddedThumbnailProviderAsync(c);
    }

    private static void VerifyDefaults(Checks c)
    {
        var local = StorageProfile.LocalFast;
        c.Equal("LocalFast 档位", StorageAccessTier.LocalFast, local.Tier);
        c.Equal("LocalFast 元数据并发", 8, local.MetadataParallelism);
        c.Equal("LocalFast 解码并发不限", (int?)null, local.DecodeParallelism);
        c.Equal("LocalFast 沿 P0 深度不限", (int?)null, local.AlongsideP0Depth);
        c.Equal("LocalFast 预取半径不限", (int?)null, local.MaxPrefetchRadius);
        c.True("LocalFast 不启用头部预读", !local.PreferBufferedHeaderRead);
        c.True("LocalFast 允许全目录扫元数据", local.AllowFullScanMetadata);
        c.Equal("LocalFast 探活间隔", TimeSpan.FromSeconds(3), local.HealthCheckInterval);
        c.Equal("LocalFast 时间容差", TimeSpan.Zero, local.RevisionTimeTolerance);

        var usb = StorageProfile.RemovableUsb;
        c.Equal("RemovableUsb 元数据并发", 2, usb.MetadataParallelism);
        c.Equal("RemovableUsb 解码并发", (int?)1, usb.DecodeParallelism);
        c.Equal("RemovableUsb 沿 P0 深度", (int?)1, usb.AlongsideP0Depth);
        c.Equal("RemovableUsb 预取半径", (int?)3, usb.MaxPrefetchRadius);
        c.True("RemovableUsb 头部预读", usb.PreferBufferedHeaderRead);
        c.Equal("RemovableUsb 探活间隔", TimeSpan.FromSeconds(5), usb.HealthCheckInterval);
        c.Equal("RemovableUsb 时间容差", TimeSpan.FromSeconds(2), usb.RevisionTimeTolerance);

        var network = StorageProfile.NetworkFile;
        c.Equal("NetworkFile 元数据并发", 3, network.MetadataParallelism);
        c.Equal("NetworkFile 解码并发", (int?)1, network.DecodeParallelism);
        c.Equal("NetworkFile 预取半径", (int?)3, network.MaxPrefetchRadius);
        c.True("NetworkFile 头部预读", network.PreferBufferedHeaderRead);
        c.Equal("NetworkFile 探活间隔", TimeSpan.FromSeconds(12), network.HealthCheckInterval);
        c.Equal("NetworkFile 时间容差", TimeSpan.FromSeconds(2), network.RevisionTimeTolerance);

        var remote = StorageProfile.RemoteProtocol;
        c.Equal("RemoteProtocol 元数据并发", 1, remote.MetadataParallelism);
        c.Equal("RemoteProtocol 解码并发", (int?)1, remote.DecodeParallelism);
        c.Equal("RemoteProtocol 不沿 P0 并行", (int?)0, remote.AlongsideP0Depth);
        c.Equal("RemoteProtocol 无预取半径", (int?)0, remote.MaxPrefetchRadius);
        c.True("RemoteProtocol 禁止全目录扫元数据", !remote.AllowFullScanMetadata);

        c.Equal("默认画像按档位", StorageProfile.NetworkFile, StorageProfile.DefaultFor(StorageAccessTier.NetworkFile));
        c.Equal("IStorageItemRef 默认画像为本机高速卷", StorageProfile.LocalFast, ((IStorageItemRef)new DefaultProfileRef()).Profile);
    }

    private static void VerifyRevisionTolerance(Checks c)
    {
        var modified = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var expected = new StorageRevision(10, modified);
        var tolerance = TimeSpan.FromSeconds(2);

        c.True("2 秒容差内时间差异通过",
            expected.Matches(new StorageRevision(10, modified.AddMilliseconds(1500)), tolerance));
        c.True("2 秒容差边界通过",
            expected.Matches(new StorageRevision(10, modified.AddSeconds(2)), tolerance));
        c.True("超出 2 秒拒绝",
            !expected.Matches(new StorageRevision(10, modified.AddMilliseconds(2500)), tolerance));
        c.True("默认复核要求修改时间精确",
            !expected.Matches(new StorageRevision(10, modified.AddMilliseconds(1500))));
        c.True("大小不同即使时间在容差内也拒绝",
            !expected.Matches(new StorageRevision(11, modified), tolerance));
        c.True("版本串不同拒绝",
            !new StorageRevision(null, null, "v1").Matches(new StorageRevision(null, null, "v2"), tolerance));
        c.True("期望值无可比字段视为通过",
            new StorageRevision(null, null).Matches(new StorageRevision(42, modified), tolerance));
        c.ThrowsExact<ArgumentOutOfRangeException>("负容差拒绝",
            () => expected.Matches(new StorageRevision(10, modified), TimeSpan.FromSeconds(-1)));
    }

    private static async Task VerifyLocalDetectionAsync(Checks c, string root)
    {
        var directory = Path.Combine(root, "profile");
        Directory.CreateDirectory(directory);
        var filePath = Path.Combine(directory, "a.jpg");
        File.WriteAllText(filePath, "profile");

        var probes = new List<string>();
        LocalStorageProfile.Configure(path =>
        {
            probes.Add(path);
            return StorageProfile.RemovableUsb;
        });

        try
        {
            var folder = new LocalFolderRef(directory);
            c.Equal("本地目录构造时探测一次", 1, probes.Count);
            c.Equal("本地目录使用探测器画像", StorageAccessTier.RemovableUsb, folder.Profile.Tier);

            var items = await EnumerateAsync(folder);
            c.Equal("枚举子项不逐项探测", 1, probes.Count);
            c.True("枚举子项继承父目录画像",
                items.Count > 0 && items.All(item => item.Profile == folder.Profile));

            var fileRef = new LocalFileRef(filePath);
            c.Equal("本地文件构造时探测一次", 2, probes.Count);
            c.Equal("本地文件画像", folder.Profile, fileRef.Profile);
        }
        finally
        {
            LocalStorageProfile.Configure(null);
        }

        c.Equal("未注入探测器时默认本机高速卷", StorageProfile.LocalFast, LocalStorageProfile.Detect(directory));

        LocalStorageProfile.Configure(_ => throw new InvalidOperationException("探测失败"));
        try
        {
            c.Equal("探测器异常退回本机高速卷", StorageProfile.LocalFast, LocalStorageProfile.Detect(directory));
        }
        finally
        {
            LocalStorageProfile.Configure(null);
        }
    }

    private static async Task VerifyEnumerationSnapshotAsync(Checks c, string root)
    {
        var directory = Path.Combine(root, "profile-enumeration");
        Directory.CreateDirectory(directory);
        var filePath = Path.Combine(directory, "photo.jpg");
        var content = new byte[1234];
        for (var index = 0; index < content.Length; index++) content[index] = (byte)(index * 31 + 7);
        File.WriteAllBytes(filePath, content);
        var modifiedUtc = new DateTime(2024, 7, 8, 9, 10, 11, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(filePath, modifiedUtc);

        var items = await EnumerateAsync(new LocalFolderRef(directory));
        var file = items.OfType<LocalFileRef>().Single(item => item.Name == "photo.jpg");
        var snapshot = file.TryGetEnumeratedBasicProperties();
        c.True("枚举文件携带属性快照", snapshot is not null, "快照为 null");
        c.Equal("快照大小", (ulong)content.Length, snapshot?.Size);
        c.Equal("快照修改时间", new DateTimeOffset(modifiedUtc), snapshot?.DateModified);
        c.SameId("枚举文件与显式引用同一身份", new LocalFileRef(filePath).StorageId, file.StorageId);

        var upperPath = Path.Combine(directory, "PHOTO.JPG");
        if (File.Exists(upperPath))
        {
            c.SameId("不区分大小写卷：枚举成员与另一种拼写同一身份",
                file.StorageId, new LocalFileRef(upperPath).StorageId);
        }
        else
        {
            c.Skip("不区分大小写卷：枚举成员与另一种拼写同一身份", "当前卷区分大小写");
        }

        File.WriteAllBytes(filePath, new byte[content.Length + 20]);
        c.Equal("快照保持枚举时大小", (ulong)content.Length, file.TryGetEnumeratedBasicProperties()?.Size);
        var live = await file.GetBasicPropertiesAsync();
        c.Equal("GetBasicPropertiesAsync 读取当前大小", (ulong)(content.Length + 20), live.Size);

        var lexicalDirectory = OperatingSystem.IsMacOS() && directory.StartsWith("/private/var/", StringComparison.Ordinal)
            ? directory["/private".Length..]
            : directory;
        var resolvedFolder = new LocalFolderRef(
            lexicalDirectory,
            LocalStorageIdentity.FromLocalPath(directory),
            StorageProfile.LocalFast);
        var resolvedChild = (await EnumerateAsync(resolvedFolder))
            .OfType<LocalFileRef>()
            .Single(item => item.Name == "photo.jpg");
        c.SameId("目录子项沿用已解析身份前缀", new LocalFileRef(filePath).StorageId, resolvedChild.StorageId);

        var linkPath = Path.Combine(directory, "link.jpg");
        try
        {
            if (!File.Exists(linkPath)) File.CreateSymbolicLink(linkPath, filePath);
        }
        catch (Exception exception)
        {
            c.Skip("枚举符号链接保持自身身份", "无法创建符号链接：" + exception.Message);
            return;
        }

        var linked = (await EnumerateAsync(new LocalFolderRef(directory)))
            .OfType<LocalFileRef>()
            .Single(item => item.Name == "link.jpg");
        var target = new LocalFileRef(filePath);
        c.True("枚举符号链接不并到目标文件身份", linked.StorageId != target.StorageId,
            $"链接 {linked.StorageId.Value} / 目标 {target.StorageId.Value}");
        c.SameId("枚举符号链接与显式引用同一身份", new LocalFileRef(linkPath).StorageId, linked.StorageId);
        c.True("枚举符号链接不携带链接自身属性快照", linked.TryGetEnumeratedBasicProperties() is null);
        var linkedLive = await linked.GetBasicPropertiesAsync();
        c.Equal("符号链接经 GetBasicPropertiesAsync 读取目标大小", (ulong)(content.Length + 20), linkedLive.Size);

        var realDirectory = Path.Combine(directory, "real-dir");
        Directory.CreateDirectory(realDirectory);
        var nestedPath = Path.Combine(realDirectory, "nested.jpg");
        File.WriteAllText(nestedPath, "nested");
        var directoryLink = Path.Combine(directory, "link-dir");
        try
        {
            if (!Directory.Exists(directoryLink)) Directory.CreateSymbolicLink(directoryLink, realDirectory);
        }
        catch (Exception exception)
        {
            c.Skip("符号链接目录子项身份", "无法创建目录符号链接：" + exception.Message);
            return;
        }

        var linkedFolder = (await EnumerateAsync(new LocalFolderRef(directory)))
            .OfType<LocalFolderRef>()
            .FirstOrDefault(item => item.Name == "link-dir");
        c.True("符号链接目录按目录项枚举", linkedFolder is not null);
        if (linkedFolder is not null)
        {
            var nested = (await EnumerateAsync(linkedFolder))
                .OfType<LocalFileRef>()
                .Single(item => item.Name == "nested.jpg");
            if (OperatingSystem.IsMacOS())
            {
                c.SameId("符号链接目录内的子项与真实目标路径引用同一身份",
                    new LocalFileRef(nestedPath).StorageId, nested.StorageId);
            }
            else
            {
                string linkNestedPath = Path.Combine(directoryLink, "nested.jpg");
                c.SameId("符号链接目录内的子项与链接路径显式引用同一身份",
                    new LocalFileRef(linkNestedPath).StorageId, nested.StorageId);
                if (OperatingSystem.IsWindows())
                {
                    c.Equal("Windows 符号链接目录内子项身份为词法大写路径",
                        "file:" + Path.GetFullPath(linkNestedPath).ToUpperInvariant(),
                        nested.StorageId.Value);
                }
            }
        }
    }

    private static async Task VerifyDirectoryLinkRootAsync(Checks c, string root)
    {
        var target = Path.Combine(root, "profile-link-target");
        Directory.CreateDirectory(target);
        var filePath = Path.Combine(target, "photo.jpg");
        File.WriteAllText(filePath, "photo");
        var link = Path.Combine(root, "profile-link-root");
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception exception)
        {
            c.Skip("根目录符号链接身份", "无法创建目录符号链接：" + exception.Message);
            return;
        }

        var items = await EnumerateAsync(new LocalFolderRef(link));
        var child = items.OfType<LocalFileRef>().Single(item => item.Name == "photo.jpg");
        var linkChildPath = Path.Combine(link, "photo.jpg");
        c.SameId("根目录链接内子项与显式引用同一身份",
            new LocalFileRef(linkChildPath).StorageId,
            child.StorageId);
        if (OperatingSystem.IsMacOS())
        {
            c.SameId("根目录链接内子项与真实路径引用同一身份",
                new LocalFileRef(filePath).StorageId,
                child.StorageId);
        }
        else if (OperatingSystem.IsWindows())
        {
            c.Equal("Windows 根目录链接内子项身份为词法大写路径",
                "file:" + Path.GetFullPath(linkChildPath).ToUpperInvariant(),
                child.StorageId.Value);
        }
    }

    private static async Task VerifyLargeEnumerationAsync(Checks c, string root)
    {
        var directory = Path.Combine(root, "profile-large-enumeration");
        Directory.CreateDirectory(directory);
        for (var index = 0; index < 1000; index++)
            File.WriteAllText(Path.Combine(directory, $"photo-{index:D4}.jpg"), "x");

        var probeCount = 0;
        LocalStorageProfile.Configure(_ =>
        {
            probeCount++;
            return StorageProfile.NetworkFile;
        });
        try
        {
            var folder = new LocalFolderRef(directory);
            var files = (await EnumerateAsync(folder)).OfType<LocalFileRef>().ToArray();
            c.Equal("1000 文件枚举完整", 1000, files.Length);
            c.Equal("1000 文件枚举只探测一次卷画像", 1, probeCount);
            c.True("1000 文件全部携带枚举属性快照",
                files.All(file => file.TryGetEnumeratedBasicProperties()?.Size == 1));
            c.True("1000 文件全部继承目录画像",
                files.All(file => file.Profile == folder.Profile));
        }
        finally
        {
            LocalStorageProfile.Configure(null);
        }
    }

    private static async Task<List<IStorageItemRef>> EnumerateAsync(IFolderRef folder)
    {
        var items = new List<IStorageItemRef>();
        await foreach (var item in folder.GetItemsAsync())
        {
            items.Add(item);
        }

        return items;
    }

    private static async Task VerifyEmbeddedThumbnailProviderAsync(Checks c)
    {
        var jpegBytes = File.ReadAllBytes("Fixtures/jpeg/color-srgb.jpg");
        var provider = new ProtocolThumbnailFileRef("DSC09999.ARW", jpegBytes);
        using var thumb = await PhotoViewer.Core.Image.ThumbnailService.GetThumbnailAsync(provider, 160);
        c.True("协议源经 IEmbeddedThumbnailProvider 直接解码缩略图", thumb is not null && thumb.Width > 0 && thumb.Height > 0);
        c.Equal("协议源缩略图优先走 ListThumb 档位", 1, provider.ListThumbCalls);
        c.Equal("协议源缩略图不触发整图 OpenReadAsync", 0, provider.OpenReadCalls);

        var unavailable = new ProtocolThumbnailFileRef("DSC09998.ARW", null);
        using var missingThumb = await PhotoViewer.Core.Image.ThumbnailService.GetThumbnailAsync(unavailable, 160);
        c.True("协议源无缩略图时返回 null", missingThumb is null);
        c.Equal("协议源无缩略图时仍不回退整图 OpenReadAsync", 0, unavailable.OpenReadCalls);
    }

    private sealed class ProtocolThumbnailFileRef(string name, byte[]? thumbBytes)
        : IFileRef, IEmbeddedThumbnailProvider
    {
        public int OpenReadCalls { get; private set; }
        public int ListThumbCalls { get; private set; }

        public string Name => name;
        public Uri Path => new($"ptp://camera/{name}");
        public StorageItemId StorageId => StorageItemId.FromUri(Path);
        public StorageProfile Profile => StorageProfile.RemoteProtocol;
        public string? TryGetLocalPath() => null;

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            OpenReadCalls++;
            throw new InvalidOperationException("RemoteProtocol 缩略图不应触发整图读取");
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new StorageItemBasicProperties(null, null));

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(null);

        public Task<Stream?> OpenThumbnailStreamAsync(
            EmbeddedThumbnailTier tier,
            CancellationToken cancellationToken = default)
        {
            if (tier == EmbeddedThumbnailTier.ListThumb) ListThumbCalls++;
            if (thumbBytes is null || tier != EmbeddedThumbnailTier.ListThumb)
                return Task.FromResult<Stream?>(null);
            return Task.FromResult<Stream?>(new MemoryStream(thumbBytes, writable: false));
        }
    }

    private sealed class DefaultProfileRef : IStorageItemRef
    {
        public string Name => "default";

        public Uri Path => new("provider://default/item");

        public StorageItemId StorageId => StorageItemId.FromUri(Path);

        public string? TryGetLocalPath() => null;
    }
}
