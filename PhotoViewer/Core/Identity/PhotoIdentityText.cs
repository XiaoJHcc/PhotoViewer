using System.Globalization;

namespace PhotoViewer.Core.Identity;

/// <summary>
/// 身份字段的唯一规范化与解析口径：探针构造、匹配器比较与数据库列值共用。
/// </summary>
internal static class PhotoIdentityText
{
    /// <summary>唯一标识统一 trim + 小写，空串视为缺失。</summary>
    internal static string? NormalizeUniqueId(string? value)
        => NormalizeTrim(value)?.ToLowerInvariant();

    /// <summary>全零标识是相机/编辑器的占位值，不能作为跨照片强唯一键。</summary>
    internal static bool HasNonZeroIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (var character in value.Trim())
        {
            if (char.IsAsciiLetterOrDigit(character) && character != '0') return true;
        }

        return false;
    }

    /// <summary>厂商与机型统一 trim + 大写。</summary>
    internal static string? NormalizeUpper(string? value)
        => NormalizeTrim(value)?.ToUpperInvariant();

    internal static string? NormalizeTrim(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>主文件名去路径、去扩展名后小写；空值返回 null。</summary>
    internal static string? NormalizeStem(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(value.Trim()));
        return string.IsNullOrWhiteSpace(stem) ? null : stem.ToLowerInvariant();
    }

    /// <summary>拍摄墙钟只保留到秒并统一为 <see cref="DateTimeKind.Unspecified"/>，时区偏移单独承载。</summary>
    internal static DateTime? NormalizeWallTime(DateTime? value)
    {
        if (value is not { } time) return null;
        return new DateTime(
            time.Year, time.Month, time.Day,
            time.Hour, time.Minute, time.Second,
            DateTimeKind.Unspecified);
    }

    /// <summary>亚秒取前 3 位数字并补零到毫秒；无数字返回 null。</summary>
    internal static string? NormalizeSubSec(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        Span<char> digits = stackalloc char[3];
        int length = 0;
        foreach (char character in value)
        {
            if (!char.IsAsciiDigit(character)) continue;
            digits[length++] = character;
            if (length == 3) break;
        }

        if (length == 0) return null;
        while (length < 3) digits[length++] = '0';
        return new string(digits);
    }

    /// <summary>
    /// 把 EXIF OffsetTimeOriginal 的 <c>+08:00</c> / <c>-05:00</c> 形式规范为同样的文本；
    /// 非法值返回 null，不把无法解释的字符串带进身份比较。
    /// </summary>
    internal static string? NormalizeUtcOffset(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var text = value.Trim();
        if (text.Length < 3) return null;

        int sign = text[0] switch
        {
            '+' => 1,
            '-' => -1,
            _ => 0,
        };
        if (sign == 0) return null;

        if (!TimeSpan.TryParse(text.AsSpan(1), CultureInfo.InvariantCulture, out var magnitude))
            return null;

        var offset = TimeSpan.FromMinutes(sign * magnitude.TotalMinutes);
        return FormatUtcOffset(offset);
    }

    /// <summary>把时区偏移格式化为 <c>+08:00</c>；超出 ±14 小时返回 null。</summary>
    internal static string? FormatUtcOffset(TimeSpan? value)
    {
        if (value is not { } offset) return null;

        int totalMinutes = (int)Math.Round(offset.TotalMinutes, MidpointRounding.AwayFromZero);
        if (totalMinutes < -14 * 60 || totalMinutes > 14 * 60) return null;

        char sign = totalMinutes < 0 ? '-' : '+';
        int absolute = Math.Abs(totalMinutes);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{sign}{absolute / 60:00}:{absolute % 60:00}");
    }
}
