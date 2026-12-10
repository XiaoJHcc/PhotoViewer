using System.Collections.Immutable;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Input;

namespace PhotoViewer.Core.Settings;

/// <summary>设置项的文件格式定义：稳定 Id、显示名、默认扩展名与默认启用状态。</summary>
public sealed record FileFormatDefinition(
    string Id,
    string DisplayName,
    ImmutableArray<string> Extensions,
    bool IsEnabledByDefault);

/// <summary>EXIF 展示字段定义：稳定 Id（等于属性名）、显示名与默认启用状态。</summary>
public sealed record ExifFieldDefinition(string Id, string DisplayName, bool IsEnabledByDefault);

/// <summary>控制栏命令定义：稳定 Id、展示文案与默认绑定。</summary>
public sealed record CommandDefinition(
    string Id,
    string Name,
    string Icon,
    string Tooltip,
    bool IsVisibleByDefault,
    AppGesture? PrimaryGesture = null,
    AppGesture? SecondaryGesture = null);

/// <summary>三张可排序表与命令绑定的稳定目录；图标与扩展名只在这里维护，显示名与提示取 <see cref="Strings"/> 文案令牌。</summary>
public static class SettingsCatalog
{
    public static ImmutableArray<FileFormatDefinition> FileFormats { get; } =
    [
        new("jpg", "JPG", [".jpg", ".jpeg"], true),
        new("heif", "HEIF", [".heif", ".heic", ".avif", ".hif"], true),
        new("png", "PNG", [".png"], true),
        new("tiff", "TIFF", [".tiff", ".tif"], false),
        new("webp", "WebP", [".webp"], true),
        new("raw", "RAW", [".cr2", ".cr3", ".nef", ".arw", ".dng", ".raf", ".orf", ".rw2", ".srw"], true),
        new("bmp", "BMP", [".bmp"], false),
        new("gif", "GIF", [".gif"], false),
    ];

    public static ImmutableArray<ExifFieldDefinition> ExifFields { get; } =
    [
        new("Aperture", Strings.Exif.Aperture, true),
        new("ExposureTime", Strings.Exif.Shutter, true),
        new("Iso", Strings.Exif.Iso, true),
        new("EquivFocalLength", Strings.Exif.EquivFocalLength, true),
        new("FocalLength", Strings.Exif.FocalLength, false),
        new("CameraModel", Strings.Exif.CameraModel, false),
        new("LensModel", Strings.Exif.LensModel, false),
        new("DateTimeOriginal", Strings.Exif.ShotTime, false),
        new("ExposureBias", Strings.Exif.ExposureBias, false),
        new("WhiteBalance", Strings.Exif.WhiteBalance, false),
        new("Flash", Strings.Exif.Flash, false),
    ];

    public static ImmutableArray<CommandDefinition> Commands { get; } =
    [
        new("Open", Strings.Command.Open, "\uf6b5", Strings.Command.Open, false,
            Key(GestureKey.N, GestureModifiers.Control),
            Key(GestureKey.O, GestureModifiers.Control)),
        new("Previous", Strings.Command.Previous, "\uf151", Strings.Command.Previous, true,
            Key(GestureKey.Left),
            Mouse(MouseAction.WheelUp)),
        new("Next", Strings.Command.Next, "\uf152", Strings.Command.Next, true,
            Key(GestureKey.Right),
            Mouse(MouseAction.WheelDown)),
        new("Exchange", Strings.Command.Exchange, "\uf5ea", Strings.Command.Exchange, true,
            Key(GestureKey.Z),
            Mouse(MouseAction.MiddleClick)),
        new("Fit", Strings.Command.Fit, "\uf1b2", Strings.Command.Fit, true,
            Key(GestureKey.D0, GestureModifiers.Control),
            Key(GestureKey.F)),
        new("ZoomInPreset", Strings.Command.ZoomInPreset, "\ufaac", Strings.Command.ZoomInTooltip, true,
            Key(GestureKey.OemPlus, GestureModifiers.Control)),
        new("ZoomOutPreset", Strings.Command.ZoomOutPreset, "\uf94e", Strings.Command.ZoomOutTooltip, true,
            Key(GestureKey.OemMinus, GestureModifiers.Control)),
        new("ZoomInScale", Strings.Command.ZoomInScale, "\ufaac", Strings.Command.ZoomInTooltip, false,
            Mouse(MouseAction.WheelUp, GestureModifiers.Control)),
        new("ZoomOutScale", Strings.Command.ZoomOutScale, "\uf94e", Strings.Command.ZoomOutTooltip, false,
            Mouse(MouseAction.WheelDown, GestureModifiers.Control)),
        new("ToggleAnalysisView", Strings.Command.ToggleAnalysis, "\ufad2", Strings.Command.ToggleAnalysisTooltip, false),
        new("ToggleEnhance", Strings.Command.ToggleEnhance, "\uf406", Strings.Command.ToggleEnhance, true,
            Key(GestureKey.E)),
        new("SetRating0", Strings.Command.SetRating(0), "\uf4f4", Strings.Format.StarCount(0), false,
            Key(GestureKey.OemTilde),
            Key(GestureKey.NumPad0)),
        new("SetRating1", Strings.Command.SetRating(1), "\uf3ea", Strings.Format.StarCount(1), false,
            Key(GestureKey.D1),
            Key(GestureKey.NumPad1)),
        new("SetRating2", Strings.Command.SetRating(2), "\uf3eb", Strings.Format.StarCount(2), false,
            Key(GestureKey.D2),
            Key(GestureKey.NumPad2)),
        new("SetRating3", Strings.Command.SetRating(3), "\uf3ec", Strings.Format.StarCount(3), false,
            Key(GestureKey.D3),
            Key(GestureKey.NumPad3)),
        new("SetRating4", Strings.Command.SetRating(4), "\uf3ed", Strings.Format.StarCount(4), false,
            Key(GestureKey.D4),
            Key(GestureKey.NumPad4)),
        new("SetRating5", Strings.Command.SetRating(5), "\uf3ee", Strings.Format.StarCount(5), false,
            Key(GestureKey.D5),
            Key(GestureKey.NumPad5)),
    ];

    /// <summary>缩放预设默认倍率（12.5% / 25% / 33.333% / 50% / 75% / 100% / 200% / 400%）。</summary>
    public static ImmutableArray<double> DefaultScalePresets { get; } =
        [0.125, 0.25, 0.33333, 0.5, 0.75, 1, 2, 4];

    public static ImmutableArray<FileFormatSetting> DefaultFileFormats { get; } =
        FileFormats.Select(definition => new FileFormatSetting(definition.Id, definition.IsEnabledByDefault)).ToImmutableArray();

    public static ImmutableArray<ExifFieldSetting> DefaultExifFields { get; } =
        ExifFields.Select(definition => new ExifFieldSetting(definition.Id, definition.IsEnabledByDefault)).ToImmutableArray();

    public static ImmutableArray<HotkeySetting> DefaultHotkeys { get; } =
        Commands.Select(definition => new HotkeySetting(
            definition.Id,
            definition.IsVisibleByDefault,
            definition.PrimaryGesture,
            definition.SecondaryGesture)).ToImmutableArray();

    public static ImmutableArray<HotkeySetting> DefaultMobileHotkeys { get; } =
        DefaultHotkeys.Select(setting => setting with
        {
            IsDisplay = setting.CommandId is "Previous" or "Next" or "Exchange" or "Fit" or "ToggleAnalysisView" or "ToggleEnhance",
        }).ToImmutableArray();

    private static readonly IReadOnlyDictionary<string, FileFormatDefinition> FileFormatsById =
        FileFormats.ToDictionary(definition => definition.Id, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, ExifFieldDefinition> ExifFieldsById =
        ExifFields.ToDictionary(definition => definition.Id, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, CommandDefinition> CommandsById =
        Commands.ToDictionary(definition => definition.Id, StringComparer.Ordinal);

    public static bool TryGetFileFormat(string id, out FileFormatDefinition definition)
        => FileFormatsById.TryGetValue(id, out definition!);

    public static bool TryGetExifField(string id, out ExifFieldDefinition definition)
        => ExifFieldsById.TryGetValue(id, out definition!);

    public static bool TryGetCommand(string id, out CommandDefinition definition)
        => CommandsById.TryGetValue(id, out definition!);

    public static string ResolveCommandId(string id) => id;

    private static AppGesture Key(GestureKey key, GestureModifiers modifiers = GestureModifiers.None)
        => AppGesture.FromKey(new AppKeyGesture(key, modifiers));

    private static AppGesture Mouse(MouseAction action, GestureModifiers modifiers = GestureModifiers.None)
        => AppGesture.FromMouse(new MouseGestureEx(action, modifiers));
}
