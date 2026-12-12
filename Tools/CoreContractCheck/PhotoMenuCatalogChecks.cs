using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// MENU-01/02/06/07：主图上下文菜单的固定项、顺序、分组、触屏差异、勾选与置灰。
/// </summary>
internal static class PhotoMenuCatalogChecks
{
    public static void Run(Checks c)
    {
        c.Section("主图上下文菜单目录");

        var state = new PhotoMenuState(true, true, false, true, true);
        var desktop = PhotoMenuCatalog.Build(state, includeOpenFile: true);
        c.Equal("桌面共 8 项", 8, desktop.Count);
        c.Equal("桌面项与顺序固定", "打开文件…/打开文件夹…/胶片栏/分析栏/控制栏/雾天增强/工具…/设置…",
            string.Join("/", desktop.Select(item => item.Text)));
        c.Equal("分组序号固定", "0/0/1/1/1/2/3/3",
            string.Join("/", desktop.Select(item => item.Group)));
        c.Equal("命令标识顺序固定",
            "OpenFile/OpenFolder/Filmstrip/Analysis/ControlBar/Enhance/Tools/Settings",
            string.Join("/", desktop.Select(item => item.Id)));
        c.Equal("只有栏位与预览项是勾选项", "Filmstrip/Analysis/ControlBar/Enhance",
            string.Join("/", desktop.Where(item => item.IsCheck).Select(item => item.Id)));
        c.Equal("勾选态取状态快照", "True/False/True/True",
            string.Join("/", desktop.Where(item => item.IsCheck).Select(item => item.Checked)));

        var touch = PhotoMenuCatalog.Build(state, includeOpenFile: false);
        c.Equal("触屏省略打开文件", 7, touch.Count);
        c.True("触屏首项是打开文件夹", touch[0].Id == PhotoMenuItemId.OpenFolder && touch[0].Text == "打开文件夹…");
        c.True("触屏项集合与桌面去掉打开文件后一致",
            touch.Select(item => item.Id).SequenceEqual(desktop.Skip(1).Select(item => item.Id)));

        var empty = PhotoMenuCatalog.Build(new PhotoMenuState(false, true, true, true, false), includeOpenFile: false);
        var disabled = empty.Where(item => !item.Enabled).ToArray();
        c.Equal("无照片时只有雾天增强置灰", "Enhance", string.Join("/", disabled.Select(item => item.Id)));
        c.True("无照片时工具与设置仍可用",
            empty.Single(item => item.Id == PhotoMenuItemId.Tools).Enabled
            && empty.Single(item => item.Id == PhotoMenuItemId.Settings).Enabled);
        c.True("项集合不随照片状态增删", empty.Count == touch.Count);

        var withPhoto = PhotoMenuCatalog.Build(new PhotoMenuState(true, false, false, false, false), includeOpenFile: true);
        c.True("有照片时雾天增强可用且未勾选",
            withPhoto.Single(item => item.Id == PhotoMenuItemId.Enhance) is { Enabled: true, Checked: false });
        c.True("栏位勾选跟随共享状态",
            withPhoto.Where(item => item.Group == PhotoMenuCatalog.PaneGroup).All(item => !item.Checked));

        c.True("组序号从打开组递增到窗口组",
            desktop.Zip(desktop.Skip(1)).All(pair => pair.Second.Group - pair.First.Group is 0 or 1)
            && desktop[^1].Group == PhotoMenuCatalog.WindowGroup);

        // 宽形态显式传 includeExif:false 时必须逐位等于旧八项。
        var wide = PhotoMenuCatalog.Build(state, includeOpenFile: true, includeExif: false);
        var legacyIds = new[]
        {
            PhotoMenuItemId.OpenFile, PhotoMenuItemId.OpenFolder, PhotoMenuItemId.Filmstrip,
            PhotoMenuItemId.Analysis, PhotoMenuItemId.ControlBar, PhotoMenuItemId.Enhance,
            PhotoMenuItemId.Tools, PhotoMenuItemId.Settings,
        };
        c.True("includeExif=false 与旧八项逐位一致",
            wide.Select(item => (item.Id, item.Text, item.Group, item.IsCheck, item.Checked, item.Enabled))
                .SequenceEqual(desktop.Select(item => (item.Id, item.Text, item.Group, item.IsCheck, item.Checked, item.Enabled)))
            && wide.Select(item => item.Id).SequenceEqual(legacyIds)
            && wide.All(item => item.Id != PhotoMenuItemId.Exif),
            string.Join("/", wide.Select(item => item.Id)));

        // 手机形态在栏位组末尾多一项可勾选的 EXIF。
        var phoneState = new PhotoMenuState(true, true, false, true, true, ExifVisible: true);
        var phone = PhotoMenuCatalog.Build(phoneState, includeOpenFile: false, includeExif: true);
        c.Equal("手机形态共 8 项", 8, phone.Count);
        c.Equal("手机形态项与顺序固定", "打开文件夹…/胶片栏/分析栏/控制栏/EXIF/雾天增强/工具…/设置…",
            string.Join("/", phone.Select(item => item.Text)));
        c.Equal("手机形态分组序号固定", "0/1/1/1/1/2/3/3",
            string.Join("/", phone.Select(item => item.Group)));

        var controlIndex = phone.ToList().FindIndex(item => item.Id == PhotoMenuItemId.ControlBar);
        bool exifAfterControl = controlIndex >= 0 && controlIndex + 1 < phone.Count
            && phone[controlIndex + 1] is { Id: PhotoMenuItemId.Exif, Text: "EXIF", Group: PhotoMenuCatalog.PaneGroup };
        c.True("EXIF 紧跟控制栏并留在栏位组", exifAfterControl,
            controlIndex >= 0 ? string.Join("/", phone.Skip(controlIndex).Select(item => item.Id)) : "缺少控制栏项");

        var exifItem = phone.Single(item => item.Id == PhotoMenuItemId.Exif);
        c.True("EXIF 为可勾选项且勾选态取开关", exifItem is { IsCheck: true, Checked: true, Enabled: true },
            exifItem.ToString() ?? string.Empty);

        var phoneExifOff = PhotoMenuCatalog.Build(phoneState with { ExifVisible = false }, includeOpenFile: false, includeExif: true);
        c.True("EXIF 关时该项未勾选且不离开菜单",
            phoneExifOff.Count == phone.Count
                && phoneExifOff.Single(item => item.Id == PhotoMenuItemId.Exif) is { IsCheck: true, Checked: false },
            string.Join("/", phoneExifOff.Where(item => item.IsCheck).Select(item => item.Checked)));

        // MENU-09：移动端在打开文件夹正下方提供「分享」，无照片时置灰。
        var mobileShare = PhotoMenuCatalog.Build(phoneState, includeOpenFile: false, includeExif: true, includeShare: true);
        c.Equal("移动端含分享与 EXIF 共 9 项", 9, mobileShare.Count);
        c.Equal("分享紧跟在打开文件夹正下方并同属打开组",
            "打开文件夹…/分享/胶片栏/分析栏/控制栏/EXIF/雾天增强/工具…/设置…",
            string.Join("/", mobileShare.Select(item => item.Text)));
        c.Equal("分享与打开文件夹同属组 0", "0/0/1/1/1/1/2/3/3",
            string.Join("/", mobileShare.Select(item => item.Group)));
        c.True("有照片时分享可用", mobileShare.Single(item => item.Id == PhotoMenuItemId.Share).Enabled);

        var mobileEmpty = PhotoMenuCatalog.Build(new PhotoMenuState(false, true, true, true, false),
            includeOpenFile: false, includeExif: true, includeShare: true);
        var mobileDisabled = mobileEmpty.Where(item => !item.Enabled).Select(item => item.Id).ToArray();
        c.Equal("无照片时分享与雾天增强置灰", "Share/Enhance", string.Join("/", mobileDisabled));

        // 移动端宽形态 AI 版：栏位组中「相似聚类」紧跟「胶片栏」下一行；胶片栏隐藏时置灰且保留勾选态。
        var wideAiState = new PhotoMenuState(true, true, false, true, false, ExifVisible: false, SimilarityVisible: true);
        var wideAi = PhotoMenuCatalog.Build(wideAiState, includeOpenFile: false, includeExif: false, includeShare: true, includeSimilarity: true);
        c.Equal("移动端宽形态 AI 版项与顺序固定",
            "打开文件夹…/分享/胶片栏/相似聚类/分析栏/控制栏/雾天增强/工具…/设置…",
            string.Join("/", wideAi.Select(item => item.Text)));
        c.Equal("相似聚类与胶片栏同属栏位组", "0/0/1/1/1/1/2/3/3",
            string.Join("/", wideAi.Select(item => item.Group)));
        var simItem = wideAi.Single(item => item.Id == PhotoMenuItemId.Similarity);
        c.True("胶片栏可见时相似聚类可用且同步勾选态", simItem is { IsCheck: true, Checked: true, Enabled: true },
            simItem.ToString() ?? string.Empty);

        var wideAiFilmHidden = PhotoMenuCatalog.Build(wideAiState with { FilmVisible = false },
            includeOpenFile: false, includeExif: false, includeShare: true, includeSimilarity: true);
        var simDisabled = wideAiFilmHidden.Single(item => item.Id == PhotoMenuItemId.Similarity);
        c.True("胶片栏隐藏时相似聚类置灰且保留勾选态", simDisabled is { IsCheck: true, Checked: true, Enabled: false },
            simDisabled.ToString() ?? string.Empty);

        // 分享选项格式化与多格式规则校验。
        c.Equal("字节大小格式化", "512 B", PhotoShareMenuCatalog.FormatFileSize(512));
        c.Equal("KB 大小格式化", "3.8 KB", PhotoShareMenuCatalog.FormatFileSize(3891));
        c.Equal("MB 大小格式化", "42.3 MB", PhotoShareMenuCatalog.FormatFileSize(44_354_560));
        c.Equal("GB 大小格式化", "1.50 GB", PhotoShareMenuCatalog.FormatFileSize(1_610_612_736));
        c.True("未知大小返回 null", PhotoShareMenuCatalog.FormatFileSize(null) == null
            && PhotoShareMenuCatalog.FormatFileSize(0) == null);

        var rules = new[]
        {
            new PhotoFormatRule("jpg", "JPG", [".jpg", ".jpeg"], true),
            new PhotoFormatRule("heif", "HEIF", [".hif", ".heif", ".heic"], true),
            new PhotoFormatRule("raw", "RAW", [".arw", ".cr3", ".dng"], true),
        };
        ImageFile MakeFile(string name, ulong size) => new(new StubShareFileRef(name, size));

        // 单张 JPG：仅 1 项原文件，不展开二级菜单。
        var singleJpg = MakeFile("DSC0002.JPG", 912_384);
        PhotoGroupMap.Build([singleJpg], true, rules);
        var singleJpgOpts = PhotoShareMenuCatalog.Build(singleJpg);
        c.Equal("单张 JPG 仅 1 项且直接分享", "JPG", string.Join("/", singleJpgOpts.Select(o => o.Title)));
        c.True("单张 JPG 不展开二级菜单", !PhotoShareMenuCatalog.RequiresSubmenu(singleJpgOpts));

        // HIF + ARW：主文件 HIF 居首，伴侣 ARW 紧随，并追加转换JPG。
        var hif = MakeFile("DSC0001.HIF", 8_808_038);
        var arw1 = MakeFile("DSC0001.ARW", 44_354_560);
        PhotoGroupMap.Build([arw1, hif], true, rules);
        var hifArwOpts = PhotoShareMenuCatalog.Build(hif);
        c.Equal("HIF+ARW 顺序固定且含转换JPG", "HIF/ARW/转换JPG",
            string.Join("/", hifArwOpts.Select(o => o.Title)));
        c.Equal("HIF+ARW 副标题带文件大小", "8.4 MB/42.3 MB/",
            string.Join("/", hifArwOpts.Select(o => o.Subtitle ?? string.Empty)));
        c.True("HIF+ARW 展开二级菜单且正确标记 RAW",
            PhotoShareMenuCatalog.RequiresSubmenu(hifArwOpts)
            && !hifArwOpts[0].IsRaw && hifArwOpts[1].IsRaw
            && hifArwOpts[2].Kind == PhotoShareOptionKind.ConvertToJpg
            && ReferenceEquals(hifArwOpts[2].File, hif));

        // JPG + ARW：已有 JPG，不显示转换JPG。
        var jpg3 = MakeFile("DSC0003.JPG", 46_796);
        var arw3 = MakeFile("DSC0003.ARW", 44_354_560);
        PhotoGroupMap.Build([jpg3, arw3], true, rules);
        var jpgArwOpts = PhotoShareMenuCatalog.Build(jpg3);
        c.Equal("JPG+ARW 不显示转换JPG", "JPG/ARW",
            string.Join("/", jpgArwOpts.Select(o => o.Title)));
        c.True("JPG+ARW 展开二级菜单", PhotoShareMenuCatalog.RequiresSubmenu(jpgArwOpts));

        // 单张 ARW：展开二级菜单（ARW + 转换JPG）。
        var singleArw = MakeFile("DSC0004.ARW", 44_354_560);
        PhotoGroupMap.Build([singleArw], true, rules);
        var singleArwOpts = PhotoShareMenuCatalog.Build(singleArw);
        c.Equal("单张 ARW 展开原文件与转换JPG", "ARW/转换JPG",
            string.Join("/", singleArwOpts.Select(o => o.Title)));
        c.True("单张 ARW 展开二级菜单", PhotoShareMenuCatalog.RequiresSubmenu(singleArwOpts));

        // PhotoShareJpegExporter：带方向 6 的 4×2 图像导出为有效 2×4 正立 JPEG 并保留主名。
        string exportRoot = Path.Combine(Path.GetTempPath(), "pv-share-export-check-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var pixels = new byte[4 * 2 * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 40; pixels[i + 1] = 160; pixels[i + 2] = 220; pixels[i + 3] = 255;
            }
            var src = new DecodedImage(pixels, 4, 2, 16, PixelEncoding.Bgra32,
                PhotoViewer.Core.Imaging.ImageColorSpace.DisplayP3, 4, 2, orientation: 6);
            try
            {
                string outPath = PhotoShareJpegExporter.EncodeDecodedToJpeg(src, "DSC0001.HIF", exportRoot);
                c.Equal("导出文件名保留原主名并改扩展名为 .jpg", "DSC0001.jpg", Path.GetFileName(outPath));
                byte[] bytes = System.IO.File.ReadAllBytes(outPath);
                c.True("导出文件为有效 JPEG（SOI/EOI）", bytes.Length > 100 && bytes[0] == 0xFF && bytes[1] == 0xD8);
                using var decodedBack = SkiaSharp.SKBitmap.Decode(bytes);
                c.True("导出 JPEG 已按方向 6 归正为 2×4", decodedBack != null && decodedBack.Width == 2 && decodedBack.Height == 4,
                    decodedBack != null ? $"{decodedBack.Width}x{decodedBack.Height}" : "null");
            }
            finally
            {
                src.Release();
            }
        }
        finally
        {
            if (Directory.Exists(exportRoot)) Directory.Delete(exportRoot, recursive: true);
        }
    }

    private sealed class StubShareFileRef(string name, ulong size) : IFileRef
    {
        public string Name { get; } = name;
        public Uri Path { get; } = new($"file:///stub/{name}");
        public StorageItemId StorageId => LocalStorageIdentity.FromLocalPath(Path.LocalPath);
        public string? TryGetLocalPath() => null;
        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() => new(size, DateTimeOffset.UtcNow);
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken ct = default)
            => Task.FromResult(new StorageItemBasicProperties(size, DateTimeOffset.UtcNow));
        public Task<Stream> OpenReadAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IFolderRef?> GetParentAsync(CancellationToken ct = default) => Task.FromResult<IFolderRef?>(null);
    }
}
