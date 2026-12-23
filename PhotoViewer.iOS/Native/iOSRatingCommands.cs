using System.Globalization;

namespace PhotoViewer.iOS.Native;

/// <summary>评分快捷命令（<c>SetRating0</c>–<c>SetRating5</c>）标识解析的单一入口。</summary>
internal static class iOSRatingCommands
{
    /// <summary>评分命令标识前缀。</summary>
    private const string Prefix = "SetRating";

    /// <summary>解析评分快捷命令标识；非评分命令或后缀非法时返回 false。</summary>
    /// <param name="command">共享命令标识。</param>
    /// <param name="rating">解析出的星级（0–5）。</param>
    /// <returns>是否为合法评分命令。</returns>
    internal static bool TryParse(string command, out int rating)
    {
        rating = 0;
        if (!command.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        return int.TryParse(command.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out rating);
    }
}
