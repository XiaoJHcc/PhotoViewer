using System;
using System.Collections.Generic;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>胶片卡片文件名行的行内格式标签档位（FILM-05）。</summary>
public enum FilmCardTagMode
{
    /// <summary>不显示标签（空间不足、无扩展名或未匹配已支持格式）。</summary>
    None,

    /// <summary>完整格式标题并排（如 JPG，或 JPG + RAW）。</summary>
    Full,

    /// <summary>单格式或非常用组合的首字母并排（如 J，或 J + P）。</summary>
    Abbreviated,

    /// <summary>相机常用双格式的首字母组合单标签（随格式优先级：J+R / R+J / H+R / R+H）。</summary>
    Compact,
}

/// <summary>胶片卡片文件名行与格式标签的令牌度量（按卡片档位取值）。</summary>
public readonly record struct FilmCardNameMetrics(
    double SlotWidth,
    double RowHeight,
    double NameFontSize,
    double TagFontSize,
    double TagHeight,
    double TagPaddingX,
    double TagMinWidth,
    double TagCornerRadius,
    double NameGap,
    double TagGap)
{
    /// <summary>按大档或小档取共享设计令牌度量。</summary>
    public static FilmCardNameMetrics ForTier(FilmCardTier tier) => tier == FilmCardTier.Large
        ? new FilmCardNameMetrics(
            DesignTokens.FilmCardNameWidth,
            DesignTokens.FilmCardNameHeight,
            DesignTokens.FilmCardNameFontSize,
            DesignTokens.FilmCardFormatTagFontSize,
            DesignTokens.FilmCardFormatTagHeight,
            DesignTokens.FilmCardFormatTagPaddingX,
            DesignTokens.FilmCardFormatTagMinWidth,
            DesignTokens.FilmCardFormatTagCornerRadius,
            DesignTokens.FilmCardFormatTagNameGap,
            DesignTokens.FilmCardFormatTagGap)
        : new FilmCardNameMetrics(
            DesignTokens.FilmCardSmallNameWidth,
            DesignTokens.FilmCardSmallNameHeight,
            DesignTokens.FilmCardSmallNameFontSize,
            DesignTokens.FilmCardSmallFormatTagFontSize,
            DesignTokens.FilmCardSmallFormatTagHeight,
            DesignTokens.FilmCardSmallFormatTagPaddingX,
            DesignTokens.FilmCardSmallFormatTagMinWidth,
            DesignTokens.FilmCardSmallFormatTagCornerRadius,
            DesignTokens.FilmCardSmallFormatTagNameGap,
            DesignTokens.FilmCardSmallFormatTagGap);
}

/// <summary>单枚行内格式标签在文件名槽内的定位矩形与文案（坐标相对文件名槽左上角）。</summary>
public readonly record struct FilmCardTagItem(
    string Text,
    double X,
    double Y,
    double Width,
    double Height,
    double CornerRadius);

/// <summary>胶片卡片文件名行的最终排版方案（坐标相对文件名槽左上角）。</summary>
public readonly record struct FilmCardNameResult(
    string Stem,
    double StemX,
    double StemWidth,
    bool TruncateStem,
    FilmCardTagMode TagMode,
    IReadOnlyList<FilmCardTagItem> Tags,
    double TotalWidth);

/// <summary>
/// 胶片卡片文件名主体与行内格式标签的平台中立自适应排版（FILM-05）：
/// 按槽宽从宽到窄依次尝试「完整并排 → 紧凑格式（常用组合单标签 / 其他首字母并排）→ 仅完整主体 → 尾部省略主体」，
/// 绝不为容纳标签而截断文件名主体，也不将多格式合并组退化为单格式标签。
/// </summary>
public static class FilmCardNameLayout
{
    private const double FitEpsilon = 0.05;

    /// <summary>按卡片档位与平台字体测量函数计算文件名主体与格式标签排版。</summary>
    /// <param name="tier">卡片档位（大档 / 小档）。</param>
    /// <param name="stem">去掉最后一个扩展名后的文件名主体。</param>
    /// <param name="formatNames">组内或单文件的规范格式标题列表（按格式优先级排序）。</param>
    /// <param name="measureName">测量文件名主体宽度的回调（逻辑点）。</param>
    /// <param name="measureTag">测量单枚标签文字宽度的回调（逻辑点）。</param>
    public static FilmCardNameResult Resolve(
        FilmCardTier tier,
        string stem,
        IReadOnlyList<string>? formatNames,
        Func<string, double> measureName,
        Func<string, double> measureTag)
        => Resolve(FilmCardNameMetrics.ForTier(tier), stem, formatNames, measureName, measureTag);

    /// <summary>按显式度量与平台字体测量函数计算文件名主体与格式标签排版。</summary>
    public static FilmCardNameResult Resolve(
        FilmCardNameMetrics metrics,
        string stem,
        IReadOnlyList<string>? formatNames,
        Func<string, double> measureName,
        Func<string, double> measureTag)
    {
        ArgumentNullException.ThrowIfNull(measureName);
        ArgumentNullException.ThrowIfNull(measureTag);

        string safeStem = stem ?? string.Empty;
        double slotWidth = Math.Max(0, metrics.SlotWidth);
        double stemWidth = Math.Max(0, measureName(safeStem));

        // 仅当主体自身完整放得下时才尝试附加格式标签；绝不为放标签而截断主体。
        if (stemWidth <= slotWidth + FitEpsilon)
        {
            var normalized = NormalizeFormats(formatNames);
            if (normalized.Count > 0)
            {
                // 档位 1：完整格式标题并排（如 JPG，或 JPG + RAW）
                if (TryLayoutTags(metrics, safeStem, stemWidth, normalized, FilmCardTagMode.Full, measureTag, out var full))
                    return full;

                // 档位 2：常用组合直接用组合单标签，其他组合直接用首字母并排。
                if (TryCompactLabel(normalized) is { } compactLabel)
                {
                    if (TryLayoutTags(metrics, safeStem, stemWidth, [compactLabel], FilmCardTagMode.Compact, measureTag, out var compact))
                        return compact;
                }
                else
                {
                    var initials = new string[normalized.Count];
                    for (int i = 0; i < normalized.Count; i++)
                        initials[i] = normalized[i].Substring(0, 1);
                    if (TryLayoutTags(metrics, safeStem, stemWidth, initials, FilmCardTagMode.Abbreviated, measureTag, out var abbreviated))
                        return abbreviated;
                }
            }

            // 档位 3：隐藏标签，居中完整显示文件名主体
            double clampedStemWidth = Math.Min(stemWidth, slotWidth);
            double centeredX = Math.Max(0, (slotWidth - clampedStemWidth) / 2);
            return new FilmCardNameResult(
                safeStem,
                centeredX,
                clampedStemWidth,
                TruncateStem: false,
                FilmCardTagMode.None,
                Array.Empty<FilmCardTagItem>(),
                clampedStemWidth);
        }

        // 档位 4：隐藏标签，仅当主体自身超宽时尾部省略截断
        return new FilmCardNameResult(
            safeStem,
            0,
            slotWidth,
            TruncateStem: true,
            FilmCardTagMode.None,
            Array.Empty<FilmCardTagItem>(),
            slotWidth);
    }

    /// <summary>尝试将常用相机双格式组合（JPG+RAW、HEIF+RAW）折叠为紧凑单标签文本，顺序随格式优先级。</summary>
    public static string? TryCompactLabel(IReadOnlyList<string> normalizedFormats)
    {
        if (normalizedFormats.Count != 2) return null;
        string first = normalizedFormats[0];
        string second = normalizedFormats[1];
        bool isJpgRaw = (first == "JPG" && second == "RAW") || (first == "RAW" && second == "JPG");
        bool isHeifRaw = (first == "HEIF" && second == "RAW") || (first == "RAW" && second == "HEIF");
        if (!isJpgRaw && !isHeifRaw) return null;
        return $"{first[0]}+{second[0]}";
    }

    private static List<string> NormalizeFormats(IReadOnlyList<string>? formatNames)
    {
        var result = new List<string>();
        if (formatNames == null || formatNames.Count == 0) return result;
        for (int i = 0; i < formatNames.Count; i++)
        {
            var raw = formatNames[i]?.Trim();
            if (string.IsNullOrEmpty(raw)) continue;
            var upper = raw.ToUpperInvariant();
            if (!result.Contains(upper)) result.Add(upper);
        }
        return result;
    }

    private static bool TryLayoutTags(
        FilmCardNameMetrics metrics,
        string stem,
        double stemWidth,
        IReadOnlyList<string> labels,
        FilmCardTagMode mode,
        Func<string, double> measureTag,
        out FilmCardNameResult result)
    {
        double tagsTotalWidth = 0;
        var widths = new double[labels.Count];
        for (int i = 0; i < labels.Count; i++)
        {
            double textWidth = Math.Max(0, measureTag(labels[i]));
            double tagWidth = Math.Max(metrics.TagMinWidth, textWidth + metrics.TagPaddingX * 2);
            widths[i] = tagWidth;
            tagsTotalWidth += tagWidth;
        }
        if (labels.Count > 1) tagsTotalWidth += (labels.Count - 1) * metrics.TagGap;

        double gap = stemWidth > 0 ? metrics.NameGap : 0;
        double totalWidth = stemWidth + gap + tagsTotalWidth;
        if (totalWidth > metrics.SlotWidth + FitEpsilon)
        {
            result = default;
            return false;
        }

        double startX = Math.Max(0, (metrics.SlotWidth - totalWidth) / 2);
        double tagY = (metrics.RowHeight - metrics.TagHeight) / 2;
        double cursor = startX + stemWidth + gap;
        var items = new FilmCardTagItem[labels.Count];
        for (int i = 0; i < labels.Count; i++)
        {
            items[i] = new FilmCardTagItem(
                labels[i],
                cursor,
                tagY,
                widths[i],
                metrics.TagHeight,
                metrics.TagCornerRadius);
            cursor += widths[i] + metrics.TagGap;
        }

        result = new FilmCardNameResult(
            stem,
            startX,
            stemWidth,
            TruncateStem: false,
            mode,
            items,
            totalWidth);
        return true;
    }
}
