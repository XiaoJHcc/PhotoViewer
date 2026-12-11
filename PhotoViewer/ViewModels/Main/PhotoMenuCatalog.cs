using System.Globalization;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Library;

namespace PhotoViewer.ViewModels.Main;

/// <summary>主图上下文菜单的命令标识；各端据此映射原生图标与执行入口（MENU-01/02/06/07）。</summary>
public enum PhotoMenuItemId
{
    /// <summary>打开文件…（仅桌面；触屏平台无此项）。</summary>
    OpenFile,
    /// <summary>打开文件夹…。</summary>
    OpenFolder,
    /// <summary>分享（仅移动端；无当前照片时置灰，多选项时为二级菜单入口）。</summary>
    Share,
    /// <summary>胶片栏显隐（勾选）。</summary>
    Filmstrip,
    /// <summary>相似聚类面板显隐（勾选；仅移动端宽形态 AI 版，位于胶片栏下一行）。</summary>
    Similarity,
    /// <summary>分析栏显隐（勾选）。</summary>
    Analysis,
    /// <summary>控制栏显隐（勾选）。</summary>
    ControlBar,
    /// <summary>EXIF 显隐（勾选；仅手机形态）。</summary>
    Exif,
    /// <summary>雾天增强（勾选；无当前照片时置灰）。</summary>
    Enhance,
    /// <summary>工具…。</summary>
    Tools,
    /// <summary>设置…。</summary>
    Settings,
}

/// <summary>主图菜单构建时的共享状态快照；勾选与可用性只取决于这里。</summary>
/// <param name="HasPhoto">当前是否有照片。</param>
/// <param name="FilmVisible">胶片栏是否可见。</param>
/// <param name="AnalysisVisible">分析栏是否可见。</param>
/// <param name="ControlVisible">控制栏是否可见。</param>
/// <param name="Enhanced">雾天增强是否开启。</param>
/// <param name="ExifVisible">手机形态 EXIF 开关是否打开（只在含 EXIF 项时有意义）。</param>
/// <param name="SimilarityVisible">移动端宽形态 AI 版相似聚类开关是否打开（只在含相似聚类项时有意义）。</param>
public readonly record struct PhotoMenuState(
    bool HasPhoto,
    bool FilmVisible,
    bool AnalysisVisible,
    bool ControlVisible,
    bool Enhanced,
    bool ExifVisible = false,
    bool SimilarityVisible = false);

/// <summary>主图菜单的一项：固定文案、分组序号、勾选与可用性。</summary>
/// <param name="Id">命令标识。</param>
/// <param name="Text">固定文案（含省略号约定，MENU-06）。</param>
/// <param name="Group">分组序号：打开 0、栏位 1、预览 2、窗口 3；组间由宿主插入分隔。</param>
/// <param name="IsCheck">是否为勾选项。</param>
/// <param name="Checked">勾选态（仅 <paramref name="IsCheck"/> 有意义）。</param>
/// <param name="Enabled">是否可用。</param>
public sealed record PhotoMenuItem(
    PhotoMenuItemId Id,
    string Text,
    int Group,
    bool IsCheck,
    bool Checked,
    bool Enabled);

/// <summary>移动端分享动作类型：分享现有原文件，或将主文件转换为 JPG 后分享。</summary>
public enum PhotoShareOptionKind
{
    /// <summary>直接分享组内现有原文件。</summary>
    OriginalFile,
    /// <summary>将主文件解码并编码为 JPG 后分享（仅组内无通用传播格式时出现）。</summary>
    ConvertToJpg,
}

/// <summary>移动端分享菜单的一项：既可用于单文件直接分享，也可构成二级菜单子项。</summary>
/// <param name="Kind">原文件或转换 JPG。</param>
/// <param name="Title">显示标题（原文件取大写扩展名，转换项固定为「转换JPG」）。</param>
/// <param name="Subtitle">可选副标题（原文件已知大小时给出，如 8.4 MB）。</param>
/// <param name="File">目标原文件（转换项指向主文件）。</param>
/// <param name="IsRaw">是否为 RAW 原文件（供平台区分成片/文档图标）。</param>
public sealed record PhotoShareOption(
    PhotoShareOptionKind Kind,
    string Title,
    string? Subtitle,
    ImageFile File,
    bool IsRaw);

/// <summary>
/// 移动端分享选项目录：根据当前照片组生成主文件优先的原文件列表；
/// 组内全部为不便传播格式（HEIF / RAW / TIFF 等、不含通用成片格式）时追加「转换JPG」。
/// 选项数为 1 时一级入口直接触发，≥ 2 时由平台呈现原生二级菜单。
/// </summary>
public static class PhotoShareMenuCatalog
{
    private static readonly HashSet<string> ShareFriendlyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif",
    };

    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cr2", ".cr3", ".nef", ".arw", ".dng", ".raf", ".orf", ".rw2", ".srw",
        ".nrw", ".pef", ".x3f", ".3fr", ".iiq", ".mos", ".erf", ".mef", ".mrw",
    };

    /// <summary>为当前照片生成分享选项；无照片时返回空列表。</summary>
    /// <param name="currentFile">当前选中的照片。</param>
    /// <returns>按主文件优先排列的原文件项，及按需追加的转换 JPG 项。</returns>
    public static IReadOnlyList<PhotoShareOption> Build(ImageFile? currentFile)
    {
        if (currentFile == null) return Array.Empty<PhotoShareOption>();

        var group = currentFile.Group;
        var files = new List<ImageFile>();
        var primary = group?.Representative ?? currentFile;
        files.Add(primary);
        if (group != null)
        {
            foreach (var companion in group.Companions)
            {
                if (!ReferenceEquals(companion, primary)) files.Add(companion);
            }
        }

        var options = new List<PhotoShareOption>(files.Count + 1);
        bool hasShareFriendly = false;
        foreach (var file in files)
        {
            string ext = Path.GetExtension(file.Name);
            if (ShareFriendlyExtensions.Contains(ext)) hasShareFriendly = true;
            string label = FormatExtensionLabel(file.Name);
            string? sizeText = FormatFileSize(TryGetKnownFileSize(file));
            bool isRaw = IsRawFile(file);
            options.Add(new PhotoShareOption(PhotoShareOptionKind.OriginalFile, label, sizeText, file, isRaw));
        }

        if (!hasShareFriendly)
        {
            options.Add(new PhotoShareOption(PhotoShareOptionKind.ConvertToJpg, Strings.Menu.ConvertJpg, null, primary, IsRaw: false));
        }

        return options;
    }

    /// <summary>选项数达到两项及以上时以二级菜单呈现；单项直接唤起系统分享。</summary>
    public static bool RequiresSubmenu(IReadOnlyList<PhotoShareOption> options) => options.Count >= 2;

    /// <summary>格式化文件大小（InvariantCulture，与全仓存储/预算单位一致）。</summary>
    public static string? FormatFileSize(ulong? bytes)
    {
        if (bytes is not { } value || value == 0) return null;
        if (value < 1024UL) return string.Create(CultureInfo.InvariantCulture, $"{value} B");
        if (value < 1024UL * 1024UL) return string.Create(CultureInfo.InvariantCulture, $"{value / 1024.0:0.#} KB");
        if (value < 1024UL * 1024UL * 1024UL) return string.Create(CultureInfo.InvariantCulture, $"{value / (1024.0 * 1024.0):0.0} MB");
        return string.Create(CultureInfo.InvariantCulture, $"{value / (1024.0 * 1024.0 * 1024.0):0.00} GB");
    }

    private static ulong? TryGetKnownFileSize(ImageFile file)
    {
        if (file.FileSize is { } cached && cached > 0) return cached;
        if (file.File.TryGetEnumeratedBasicProperties() is { Size: > 0 } enumerated) return enumerated.Size;
        try
        {
            if (file.File.TryGetLocalPath() is { Length: > 0 } path && System.IO.File.Exists(path))
            {
                long length = new FileInfo(path).Length;
                if (length > 0) return (ulong)length;
            }
        }
        catch
        {
            // 仅读取已知大小，不阻塞或抛错打断菜单构建。
        }
        return null;
    }

    private static string FormatExtensionLabel(string fileName)
    {
        string ext = Path.GetExtension(fileName).TrimStart('.');
        return string.IsNullOrEmpty(ext) ? fileName : ext.ToUpperInvariant();
    }

    private static bool IsRawFile(ImageFile file)
    {
        if (RawLoader.IsRawFile(file.File)) return true;
        string ext = Path.GetExtension(file.Name);
        return !string.IsNullOrEmpty(ext) && RawExtensions.Contains(ext);
    }
}

/// <summary>
/// MENU-01/02/06/07 主图上下文菜单目录：四组固定顺序（打开 / 栏位 / 预览 / 窗口），
/// 组内不重排、项集合不随照片增删（移动端另含分享，手机形态在栏位组末尾多一项 EXIF）；勾选与置灰只取共享状态快照。
/// 各端按 <see cref="PhotoMenuItem.Id"/> 映射原生图标与执行入口，只负责插入原生分隔线与落位。
/// </summary>
public static class PhotoMenuCatalog
{
    /// <summary>打开组。</summary>
    public const int OpenGroup = 0;
    /// <summary>栏位组。</summary>
    public const int PaneGroup = 1;
    /// <summary>预览组。</summary>
    public const int PreviewGroup = 2;
    /// <summary>窗口组。</summary>
    public const int WindowGroup = 3;

    /// <summary>按固定顺序构建主图菜单。</summary>
    /// <param name="state">当前共享状态。</param>
    /// <param name="includeOpenFile">是否包含「打开文件…」（桌面为 true，触屏为 false）。</param>
    /// <param name="includeExif">是否包含 EXIF 开关（只有手机形态为 true）。</param>
    /// <param name="includeShare">是否包含「分享」（仅移动端为 true，位于打开文件夹下方）。</param>
    /// <param name="includeSimilarity">是否包含「相似聚类」（仅移动端宽形态 AI 版为 true，位于胶片栏下一行；胶片栏隐藏时置灰）。</param>
    /// <returns>按显示顺序排列的菜单项。</returns>
    public static IReadOnlyList<PhotoMenuItem> Build(
        PhotoMenuState state,
        bool includeOpenFile,
        bool includeExif = false,
        bool includeShare = false,
        bool includeSimilarity = false)
    {
        var items = new List<PhotoMenuItem>(11);
        if (includeOpenFile) items.Add(new PhotoMenuItem(PhotoMenuItemId.OpenFile, Strings.Menu.OpenFile, OpenGroup, false, false, true));
        items.Add(new PhotoMenuItem(PhotoMenuItemId.OpenFolder, Strings.Menu.OpenFolder, OpenGroup, false, false, true));
        if (includeShare) items.Add(new PhotoMenuItem(PhotoMenuItemId.Share, Strings.Menu.Share, OpenGroup, false, false, state.HasPhoto));
        items.Add(new PhotoMenuItem(PhotoMenuItemId.Filmstrip, Strings.Menu.Filmstrip, PaneGroup, true, state.FilmVisible, true));
        if (includeSimilarity) items.Add(new PhotoMenuItem(PhotoMenuItemId.Similarity, Strings.Menu.Similarity, PaneGroup, true, state.SimilarityVisible, state.FilmVisible));
        items.Add(new PhotoMenuItem(PhotoMenuItemId.Analysis, Strings.Menu.Analysis, PaneGroup, true, state.AnalysisVisible, true));
        items.Add(new PhotoMenuItem(PhotoMenuItemId.ControlBar, Strings.Menu.ControlBar, PaneGroup, true, state.ControlVisible, true));
        if (includeExif) items.Add(new PhotoMenuItem(PhotoMenuItemId.Exif, Strings.Menu.Exif, PaneGroup, true, state.ExifVisible, true));
        // MENU-07：无当前照片时雾天增强置灰，其余项照常可用。
        items.Add(new PhotoMenuItem(PhotoMenuItemId.Enhance, Strings.Menu.Enhance, PreviewGroup, true, state.Enhanced, state.HasPhoto));
        items.Add(new PhotoMenuItem(PhotoMenuItemId.Tools, Strings.Menu.Tools, WindowGroup, false, false, true));
        items.Add(new PhotoMenuItem(PhotoMenuItemId.Settings, Strings.Menu.Settings, WindowGroup, false, false, true));
        return items;
    }
}
