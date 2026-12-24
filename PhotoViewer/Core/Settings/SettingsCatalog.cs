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

/// <summary>EXIF 展示字段定义：稳定 Id（等于属性名）与默认启用状态；显示名按当前语言解析。</summary>
public sealed record ExifFieldDefinition(string Id, bool IsEnabledByDefault)
{
    public string DisplayName => Id switch
    {
        "Aperture" => Strings.Exif.Aperture,
        "ExposureTime" => Strings.Exif.Shutter,
        "Iso" => Strings.Exif.Iso,
        "EquivFocalLength" => Strings.Exif.EquivFocalLength,
        "FocalLength" => Strings.Exif.FocalLength,
        "CameraModel" => Strings.Exif.CameraModel,
        "LensModel" => Strings.Exif.LensModel,
        "DateTimeOriginal" => Strings.Exif.ShotTime,
        "ExposureBias" => Strings.Exif.ExposureBias,
        "WhiteBalance" => Strings.Exif.WhiteBalance,
        "Flash" => Strings.Exif.Flash,
        _ => Id,
    };
}

/// <summary>控制栏命令定义：稳定 Id 与默认绑定；名称和提示按当前语言解析。</summary>
public sealed record CommandDefinition(
    string Id,
    string Icon,
    bool IsVisibleByDefault,
    AppGesture? PrimaryGesture = null,
    AppGesture? SecondaryGesture = null)
{
    public string Name => Id switch
    {
        "Open" => Strings.Command.Open,
        "Previous" => Strings.Command.Previous,
        "Next" => Strings.Command.Next,
        "Exchange" => Strings.Command.Exchange,
        "Fit" => Strings.Command.Fit,
        "ZoomInPreset" => Strings.Command.ZoomInPreset,
        "ZoomOutPreset" => Strings.Command.ZoomOutPreset,
        "ZoomInScale" => Strings.Command.ZoomInScale,
        "ZoomOutScale" => Strings.Command.ZoomOutScale,
        "ToggleAnalysisView" => Strings.Command.ToggleAnalysis,
        "ToggleEnhance" => Strings.Command.ToggleEnhance,
        "SetRating0" => Strings.Command.SetRating(0),
        "SetRating1" => Strings.Command.SetRating(1),
        "SetRating2" => Strings.Command.SetRating(2),
        "SetRating3" => Strings.Command.SetRating(3),
        "SetRating4" => Strings.Command.SetRating(4),
        "SetRating5" => Strings.Command.SetRating(5),
        _ => Id,
    };

    public string Tooltip => Id switch
    {
        "ZoomInPreset" or "ZoomInScale" => Strings.Command.ZoomInTooltip,
        "ZoomOutPreset" or "ZoomOutScale" => Strings.Command.ZoomOutTooltip,
        "ToggleAnalysisView" => Strings.Command.ToggleAnalysisTooltip,
        "SetRating0" => Strings.Format.StarCount(0),
        "SetRating1" => Strings.Format.StarCount(1),
        "SetRating2" => Strings.Format.StarCount(2),
        "SetRating3" => Strings.Format.StarCount(3),
        "SetRating4" => Strings.Format.StarCount(4),
        "SetRating5" => Strings.Format.StarCount(5),
        _ => Name,
    };
}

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
        new("Aperture", true),
        new("ExposureTime", true),
        new("Iso", true),
        new("EquivFocalLength", true),
        new("FocalLength", false),
        new("CameraModel", false),
        new("LensModel", false),
        new("DateTimeOriginal", false),
        new("ExposureBias", false),
        new("WhiteBalance", false),
        new("Flash", false),
    ];

    public static ImmutableArray<CommandDefinition> Commands { get; } =
    [
        new("Open", "\uf6b5", false,
            Key(GestureKey.N, GestureModifiers.Control),
            Key(GestureKey.O, GestureModifiers.Control)),
        new("Previous", "\uf151", true,
            Key(GestureKey.Left),
            Mouse(MouseAction.WheelUp)),
        new("Next", "\uf152", true,
            Key(GestureKey.Right),
            Mouse(MouseAction.WheelDown)),
        new("Exchange", "\uf5ea", true,
            Key(GestureKey.Z),
            Mouse(MouseAction.MiddleClick)),
        new("Fit", "\uf1b2", true,
            Key(GestureKey.D0, GestureModifiers.Control),
            Key(GestureKey.F)),
        new("ZoomInPreset", "\ufaac", true,
            Key(GestureKey.OemPlus, GestureModifiers.Control)),
        new("ZoomOutPreset", "\uf94e", true,
            Key(GestureKey.OemMinus, GestureModifiers.Control)),
        new("ZoomInScale", "\ufaac", false,
            Mouse(MouseAction.WheelUp, GestureModifiers.Control)),
        new("ZoomOutScale", "\uf94e", false,
            Mouse(MouseAction.WheelDown, GestureModifiers.Control)),
        new("ToggleAnalysisView", "\ufad2", false),
        new("ToggleEnhance", "\uf406", true,
            Key(GestureKey.E)),
        new("SetRating0", "\uf4f4", false,
            Key(GestureKey.OemTilde),
            Key(GestureKey.NumPad0)),
        new("SetRating1", "\uf3ea", false,
            Key(GestureKey.D1),
            Key(GestureKey.NumPad1)),
        new("SetRating2", "\uf3eb", false,
            Key(GestureKey.D2),
            Key(GestureKey.NumPad2)),
        new("SetRating3", "\uf3ec", false,
            Key(GestureKey.D3),
            Key(GestureKey.NumPad3)),
        new("SetRating4", "\uf3ed", false,
            Key(GestureKey.D4),
            Key(GestureKey.NumPad4)),
        new("SetRating5", "\uf3ee", false,
            Key(GestureKey.D5),
            Key(GestureKey.NumPad5)),
    ];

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
            IsDisplay = setting.CommandId is "Previous" or "Next" or "Exchange" or "Fit" or "ToggleEnhance",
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
