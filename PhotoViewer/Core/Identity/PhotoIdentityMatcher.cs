namespace PhotoViewer.Core.Identity;

/// <summary>参与匹配的已存身份：资产标识 + 探针 + 已知主文件名别名。</summary>
public sealed record PhotoIdentityCandidate(
    string AssetId,
    PhotoIdentityProbe Probe,
    IReadOnlyList<string>? NameAliases = null);

/// <summary>匹配层级；<see cref="Ambiguous"/> 与 <see cref="Unidentifiable"/> 都不得参与自动写入。</summary>
public enum PhotoIdentityMatchKind
{
    /// <summary>L1：UMID，或机身序列号 + ImageUniqueID，或机身序列号 + 快门计数。</summary>
    ExactUnique,

    /// <summary>L2：同墙钟 + 同名/别名，且双方有值的机型、序列号、亚秒一致。</summary>
    FullSignature,

    /// <summary>L3：同墙钟 + 亚秒与机型一致 + 曝光签名一致，允许改名。</summary>
    RenamedExact,

    /// <summary>同一层级命中多个候选，拒绝自动匹配。</summary>
    Ambiguous,

    /// <summary>缺拍摄墙钟且无 L1 强唯一键，拒绝跨文件关联。</summary>
    Unidentifiable,

    /// <summary>身份有效但没有候选命中。</summary>
    NoMatch,
}

/// <summary>匹配结果；只有 <see cref="PhotoIdentityMatchKind.ExactUnique"/>、
/// <see cref="PhotoIdentityMatchKind.FullSignature"/> 与 <see cref="PhotoIdentityMatchKind.RenamedExact"/>
/// 携带候选。</summary>
public sealed record PhotoIdentityMatch(PhotoIdentityMatchKind Kind, PhotoIdentityCandidate? Candidate);

/// <summary>
/// 确定性照片身份匹配：严格按 L1 → L2 → L3 依次判定，候选不唯一一律返回 <see cref="PhotoIdentityMatchKind.Ambiguous"/>。
/// 不使用视觉相似度、文件名模糊匹配或文件修改时间。
/// </summary>
public static class PhotoIdentityMatcher
{
    /// <summary>
    /// 只补空列：已存身份的非空字段保持原值，缺失字段才从新读取的探针补齐。
    /// </summary>
    public static PhotoIdentityProbe Enrich(PhotoIdentityProbe stored, PhotoIdentityProbe incoming)
        => PhotoIdentityProbe.Enrich(stored, incoming);

    /// <summary>按 L1 → L2 → L3 顺序匹配；L4 条件不满足时返回
    /// <see cref="PhotoIdentityMatchKind.Unidentifiable"/>。</summary>
    public static PhotoIdentityMatch Match(
        PhotoIdentityProbe probe,
        IReadOnlyList<PhotoIdentityCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(candidates);

        if (!probe.HasValidCaptureIdentity)
            return new PhotoIdentityMatch(PhotoIdentityMatchKind.Unidentifiable, null);

        var uniqueCandidates = Deduplicate(candidates);

        var exact = uniqueCandidates
            .Where(candidate => IsUniqueMatch(probe, candidate.Probe))
            .ToList();
        if (exact.Count == 1) return new PhotoIdentityMatch(PhotoIdentityMatchKind.ExactUnique, exact[0]);
        if (exact.Count > 1) return new PhotoIdentityMatch(PhotoIdentityMatchKind.Ambiguous, null);

        if (probe.CaptureWallTime is null)
            return new PhotoIdentityMatch(PhotoIdentityMatchKind.NoMatch, null);

        var fullSignature = uniqueCandidates
            .Where(candidate => IsFullSignatureMatch(probe, candidate))
            .ToList();
        if (fullSignature.Count == 1) return new PhotoIdentityMatch(PhotoIdentityMatchKind.FullSignature, fullSignature[0]);
        if (fullSignature.Count > 1) return new PhotoIdentityMatch(PhotoIdentityMatchKind.Ambiguous, null);

        var renamed = uniqueCandidates
            .Where(candidate => IsRenamedExactMatch(probe, candidate.Probe))
            .ToList();
        if (renamed.Count == 1) return new PhotoIdentityMatch(PhotoIdentityMatchKind.RenamedExact, renamed[0]);
        if (renamed.Count > 1) return new PhotoIdentityMatch(PhotoIdentityMatchKind.Ambiguous, null);

        return new PhotoIdentityMatch(PhotoIdentityMatchKind.NoMatch, null);
    }

    /// <summary>同一资产只计一次；空标识不参与去重。</summary>
    private static List<PhotoIdentityCandidate> Deduplicate(IReadOnlyList<PhotoIdentityCandidate> candidates)
    {
        var result = new List<PhotoIdentityCandidate>(candidates.Count);
        var assetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (candidate is null || candidate.Probe is null) continue;
            if (!string.IsNullOrEmpty(candidate.AssetId) && !assetIds.Add(candidate.AssetId)) continue;
            result.Add(candidate);
        }

        return result;
    }

    private static bool IsUniqueMatch(PhotoIdentityProbe probe, PhotoIdentityProbe candidate)
    {
        if (PhotoIdentityText.HasNonZeroIdentifier(probe.PtpUmid) &&
            PhotoIdentityText.HasNonZeroIdentifier(candidate.PtpUmid) &&
            string.Equals(probe.PtpUmid, candidate.PtpUmid, StringComparison.Ordinal))
        {
            return true;
        }

        bool sameSerial = PhotoIdentityText.HasNonZeroIdentifier(probe.CameraSerial) &&
            PhotoIdentityText.HasNonZeroIdentifier(candidate.CameraSerial) &&
            string.Equals(probe.CameraSerial, candidate.CameraSerial, StringComparison.Ordinal);
        if (!sameSerial) return false;

        if (PhotoIdentityText.HasNonZeroIdentifier(probe.ImageUniqueId) &&
            PhotoIdentityText.HasNonZeroIdentifier(candidate.ImageUniqueId) &&
            string.Equals(probe.ImageUniqueId, candidate.ImageUniqueId, StringComparison.Ordinal))
        {
            return true;
        }

        return probe.ShutterCount is > 0 &&
            candidate.ShutterCount is { } candidateCount &&
            probe.ShutterCount == candidateCount;
    }

    private static bool IsFullSignatureMatch(PhotoIdentityProbe probe, PhotoIdentityCandidate candidate)
    {
        var other = candidate.Probe;
        if (!SameWallTime(probe.CaptureWallTime, other.CaptureWallTime)) return false;
        if (!StemOrAliasMatches(probe.OriginalStem, candidate)) return false;
        if (!Compatible(probe.CameraModel, other.CameraModel, PhotoIdentityText.NormalizeUpper)) return false;
        if (!Compatible(probe.CameraSerial, other.CameraSerial, PhotoIdentityText.NormalizeTrim)) return false;
        if (!Compatible(probe.CaptureSubSec, other.CaptureSubSec, PhotoIdentityText.NormalizeSubSec)) return false;
        return true;
    }

    private static bool IsRenamedExactMatch(PhotoIdentityProbe probe, PhotoIdentityProbe other)
    {
        if (PhotoIdentityText.NormalizeWallTime(probe.CaptureWallTime) is not { } probeTime ||
            PhotoIdentityText.NormalizeWallTime(other.CaptureWallTime) is not { } otherTime ||
            probeTime != otherTime)
        {
            return false;
        }

        var probeSubSec = PhotoIdentityText.NormalizeSubSec(probe.CaptureSubSec);
        var otherSubSec = PhotoIdentityText.NormalizeSubSec(other.CaptureSubSec);
        if (probeSubSec is null || otherSubSec is null ||
            !string.Equals(probeSubSec, otherSubSec, StringComparison.Ordinal))
        {
            return false;
        }

        var probeModel = PhotoIdentityText.NormalizeUpper(probe.CameraModel);
        var otherModel = PhotoIdentityText.NormalizeUpper(other.CameraModel);
        if (probeModel is null || otherModel is null ||
            !string.Equals(probeModel, otherModel, StringComparison.Ordinal))
        {
            return false;
        }

        var probeSerial = PhotoIdentityText.NormalizeTrim(probe.CameraSerial);
        var otherSerial = PhotoIdentityText.NormalizeTrim(other.CameraSerial);
        if (probeSerial is not null && otherSerial is not null &&
            !string.Equals(probeSerial, otherSerial, StringComparison.Ordinal))
        {
            return false;
        }

        return ExposureCompatible(probe.FocalLengthX100, other.FocalLengthX100)
            && ExposureCompatible(probe.ApertureX100, other.ApertureX100)
            && ExposureCompatible(probe.ExposureUs, other.ExposureUs)
            && ExposureCompatible(probe.Iso, other.Iso);
    }

    /// <summary>只有双方都有值时才要求一致；任一侧缺失都不阻断。</summary>
    private static bool Compatible(string? left, string? right, Func<string?, string?> normalize)
    {
        var normalizedLeft = normalize(left);
        var normalizedRight = normalize(right);
        return normalizedLeft is null || normalizedRight is null ||
            string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
    }

    private static bool ExposureCompatible<T>(T? left, T? right) where T : struct
        => left is null || right is null || EqualityComparer<T>.Default.Equals(left.Value, right.Value);

    private static bool SameWallTime(DateTime? left, DateTime? right)
        => PhotoIdentityText.NormalizeWallTime(left) is { } leftTime &&
           PhotoIdentityText.NormalizeWallTime(right) is { } rightTime &&
           leftTime == rightTime;

    private static bool StemOrAliasMatches(string? probeStem, PhotoIdentityCandidate candidate)
    {
        var stem = PhotoIdentityText.NormalizeStem(probeStem);
        if (stem is null) return false;

        if (string.Equals(stem, PhotoIdentityText.NormalizeStem(candidate.Probe.OriginalStem), StringComparison.Ordinal))
            return true;

        if (candidate.NameAliases is not { Count: > 0 } aliases) return false;
        foreach (var alias in aliases)
        {
            if (string.Equals(stem, PhotoIdentityText.NormalizeStem(alias), StringComparison.Ordinal))
                return true;
        }

        return false;
    }

}
