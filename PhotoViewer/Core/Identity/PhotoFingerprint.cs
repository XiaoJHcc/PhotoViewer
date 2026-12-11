using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PhotoViewer.Core.Identity;

/// <summary>
/// 指纹计算的输入载荷。参与哈希的字段分列缓存，方便以后微调算法而不用重算特征向量。
/// </summary>
public sealed class PhotoFingerprintInput
{
    /// <summary>文件名去扩展名（小写）。例如 "a6702747"。</summary>
    public string FilenameNoExt { get; init; } = "";

    /// <summary>
    /// 拍摄时间（秒精度）。EXIF 拍摄墙钟按原值格式化；无 EXIF 时由调用方传入先转为 UTC 的文件修改时间。
    /// 缺失表示无法计算指纹。
    /// </summary>
    public DateTime? CaptureTime { get; init; }

    /// <summary>拍摄时间的毫秒分量字符串（EXIF SubSecTimeOriginal），缺失时为 null。</summary>
    public string? CaptureSubSec { get; init; }
}

/// <summary>
/// 多字段组合哈希生成照片指纹（IDEN-05）。
/// 设计依据：同一次曝光导出的 RAW+HIF/JPG 在文件名、拍摄时间、毫秒戳上字节级一致 → 同指纹；
/// 连拍场景通过 SubSec 毫秒区分；文件名编号循环（9999→0001）由日期自然区隔。
/// 指纹只服务特征缓存，不参与资产归并或星级仲裁。
/// </summary>
public static class PhotoFingerprint
{
    private const string WallTimeFormat = "yyyy-MM-ddTHH:mm:ss";

    /// <summary>
    /// 依据输入计算指纹字符串（40 字符小写十六进制 SHA1）。输入任一字段变更都会得到不同指纹。
    /// </summary>
    /// <param name="input">参与哈希的规范化字段；拍摄时间缺失时拒绝计算。</param>
    /// <returns>指纹字符串，可作为数据库主键。</returns>
    public static string Compute(PhotoFingerprintInput input)
    {
        if (!TryCompute(input, out string fingerprint))
            throw new ArgumentException("无法计算指纹：EXIF 拍摄时间与文件修改时间均缺失", nameof(input));
        return fingerprint;
    }

    /// <summary>
    /// 尝试计算指纹；拍摄时间缺失时返回 false，不生成空时间的伪指纹。
    /// </summary>
    /// <param name="input">参与哈希的规范化字段。</param>
    /// <param name="fingerprint">成功时为 40 字符小写十六进制 SHA1；失败为空串。</param>
    /// <returns>是否成功计算。</returns>
    public static bool TryCompute(PhotoFingerprintInput input, out string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CaptureTime.HasValue)
        {
            fingerprint = "";
            return false;
        }

        var payload = Canonicalize(input);
        using var sha = SHA1.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
        fingerprint = Convert.ToHexString(hash).ToLowerInvariant();
        return true;
    }

    /// <summary>
    /// 将输入规范化为稳定字符串形式。字段以 NUL(\0) 分隔，避免任一字段含分隔符引发歧义。
    /// </summary>
    internal static string Canonicalize(PhotoFingerprintInput input)
    {
        var sb = new StringBuilder(96);
        sb.Append("v1\0");
        sb.Append(NormalizeFilename(input.FilenameNoExt)).Append('\0');
        sb.Append(FormatWallClock(input.CaptureTime!.Value)).Append('\0');
        sb.Append(NormalizeSubSec(input.CaptureSubSec));
        return sb.ToString();
    }

    /// <summary>
    /// 拍摄时间按墙钟字面值格式化。EXIF 原值（含 <see cref="DateTimeKind.Unspecified"/> 与
    /// <see cref="DateTimeKind.Local"/>）一律不做时区换算；文件修改时间回退由调用方先转为 UTC。
    /// </summary>
    internal static string FormatWallClock(DateTime value)
        => value.ToString(WallTimeFormat, CultureInfo.InvariantCulture);

    /// <summary>文件名去扩展名 + 小写归一。调用方已做去扩展，但保险处理一次。</summary>
    private static string NormalizeFilename(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var noExt = Path.GetFileNameWithoutExtension(name);
        return noExt.ToLowerInvariant();
    }

    /// <summary>SubSec 字符串截取至毫秒精度（3 位），不足补零；空值原样。</summary>
    private static string NormalizeSubSec(string? subSec)
    {
        if (string.IsNullOrWhiteSpace(subSec)) return "";
        var digits = new StringBuilder(3);
        foreach (var c in subSec)
        {
            if (char.IsDigit(c)) digits.Append(c);
            if (digits.Length == 3) break;
        }
        if (digits.Length == 0) return "";
        while (digits.Length < 3) digits.Append('0');
        return digits.ToString();
    }
}
