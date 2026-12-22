using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhotoViewer.Core.RawDevelop;

internal sealed class ProfileCatalogIndexDto
{
    public int SchemaVersion { get; set; }

    public List<ProfileCatalogEntryDto>? Entries { get; set; }
}

internal sealed class ProfileCatalogEntryDto
{
    public string? Kind { get; set; }

    public string? Name { get; set; }

    public string? Digest { get; set; }

    public string? FileName { get; set; }

    public string? Alias { get; set; }

    public string? UniqueCameraModel { get; set; }

    public string? CameraProfileDigest { get; set; }

    public string? RenderDataFingerprint { get; set; }
}

internal sealed class ProfileBackupManifestDto
{
    public int SchemaVersion { get; set; }

    public string? PackageKind { get; set; }

    public List<ProfileBackupEntryDto>? Entries { get; set; }
}

internal sealed class ProfileBackupEntryDto
{
    public string? Kind { get; set; }

    public string? Name { get; set; }

    public string? Digest { get; set; }

    public string? FileName { get; set; }

    public string? ContentFile { get; set; }

    public string? Alias { get; set; }

    public string? UniqueCameraModel { get; set; }

    public string? CameraProfileDigest { get; set; }

    public string? RenderDataFingerprint { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = true)]
[JsonSerializable(typeof(ProfileCatalogIndexDto))]
[JsonSerializable(typeof(ProfileBackupManifestDto))]
internal sealed partial class ProfileCatalogJsonContext : JsonSerializerContext
{
}
