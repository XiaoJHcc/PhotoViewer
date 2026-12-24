using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// FILM-02 / FILM-05：胶片卡片两档的尺寸与内边距、带厚、选档、可见容量，以及大档与旧
/// <see cref="FilmstripGeometry"/> 在步长、首项起点、文档尺寸与卡片矩形上的逐位一致。
/// </summary>
internal static class FilmCardGeometryChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        RunTierMetrics(c);
        RunLargeMatchesLegacy(c);
        RunTierResolution(c);
        RunCapacity(c);
        RunSmallFrames(c);
    }

    private static void RunTierMetrics(Checks c)
    {
        c.Section("胶片卡片两档尺寸、同心圆角与带厚");
        double largeWidth = FilmCardGeometry.Width(FilmCardTier.Large);
        double largeHeight = FilmCardGeometry.Height(FilmCardTier.Large);
        double smallWidth = FilmCardGeometry.Width(FilmCardTier.Small);
        double smallHeight = FilmCardGeometry.Height(FilmCardTier.Small);
        double largeSpacing = FilmCardGeometry.Spacing(FilmCardTier.Large);
        double smallSpacing = FilmCardGeometry.Spacing(FilmCardTier.Small);
        double phoneInset = DesignTokens.ShellPhoneRowInset;
        double centeredInset = (MainScreenLayout.FileBarContentWidth - DesignTokens.FilmCardWidth) / 2;

        c.Equal("最少可见卡片数为 5", 5, FilmCardGeometry.MinVisible);
        double expectedLargeWidth = DesignTokens.FilmThumbSize + DesignTokens.FilmCardThumbInset * 2;
        double expectedLargeHeight = DesignTokens.FilmCardThumbInset + DesignTokens.FilmThumbSize
            + DesignTokens.FilmCardInfoHeight;
        double expectedSmallWidth = DesignTokens.FilmCardSmallThumbSize + DesignTokens.FilmCardSmallThumbInset * 2;
        double expectedSmallHeight = DesignTokens.FilmCardSmallThumbInset + DesignTokens.FilmCardSmallThumbSize
            + DesignTokens.FilmCardSmallInfoHeight;
        c.True("大档卡片尺寸等于缩略图边长加两侧内边距与信息区高",
            Near(largeWidth, expectedLargeWidth) && Near(largeHeight, expectedLargeHeight)
            && Near(largeWidth, DesignTokens.FilmCardWidth) && Near(largeHeight, DesignTokens.FilmCardHeight),
            $"{largeWidth}×{largeHeight}");
        c.True("小档卡片尺寸等于缩略图边长加两侧内边距与信息区高",
            Near(smallWidth, expectedSmallWidth) && Near(smallHeight, expectedSmallHeight)
            && Near(smallWidth, DesignTokens.FilmCardSmallWidth)
            && Near(smallHeight, DesignTokens.FilmCardSmallHeight),
            $"{smallWidth}×{smallHeight}");
        c.Equal("大档信息区高取 film.card.infoHeight", DesignTokens.FilmCardInfoHeight,
            FilmCardGeometry.InfoHeight(FilmCardTier.Large));
        c.Equal("小档信息区高取 film.card.small.infoHeight", DesignTokens.FilmCardSmallInfoHeight,
            FilmCardGeometry.InfoHeight(FilmCardTier.Small));
        c.True("两档卡片高等于上边距加缩略图边长加信息区高",
            Near(largeHeight, FilmCardGeometry.ThumbInset(FilmCardTier.Large)
                + FilmCardGeometry.ThumbSize(FilmCardTier.Large) + FilmCardGeometry.InfoHeight(FilmCardTier.Large))
            && Near(smallHeight, FilmCardGeometry.ThumbInset(FilmCardTier.Small)
                + FilmCardGeometry.ThumbSize(FilmCardTier.Small) + FilmCardGeometry.InfoHeight(FilmCardTier.Small)));
        c.True("两档同心圆角与文件名同宽取对应令牌",
            Near(FilmCardGeometry.CornerRadius(FilmCardTier.Large), DesignTokens.FilmCardCornerRadius)
            && Near(FilmCardGeometry.ThumbCornerRadius(FilmCardTier.Large), DesignTokens.FilmThumbCornerRadius)
            && Near(FilmCardGeometry.CornerRadius(FilmCardTier.Small), DesignTokens.FilmCardSmallCornerRadius)
            && Near(FilmCardGeometry.ThumbCornerRadius(FilmCardTier.Small),
                DesignTokens.FilmCardSmallThumbCornerRadius)
            && Near(FilmCardGeometry.NameWidth(FilmCardTier.Large), DesignTokens.FilmCardNameWidth)
            && Near(FilmCardGeometry.NameWidth(FilmCardTier.Small), DesignTokens.FilmCardSmallNameWidth)
            && Near(FilmCardGeometry.NameWidth(FilmCardTier.Large), DesignTokens.FilmThumbSize)
            && Near(FilmCardGeometry.NameWidth(FilmCardTier.Small), DesignTokens.FilmCardSmallThumbSize));
        c.True("两档卡片显式间距取各自间距令牌",
            Near(largeSpacing, DesignTokens.FilmCardSpacing)
            && Near(smallSpacing, DesignTokens.FilmCardSmallSpacing));
        c.True("宽形态主轴内边距两向两端取胶片列表内边距令牌",
            Near(FilmCardGeometry.MainLead(FilmCardTier.Large, true), DesignTokens.FilmListPadLeft)
            && Near(FilmCardGeometry.MainTrail(FilmCardTier.Large, true), DesignTokens.FilmListPadRight)
            && Near(FilmCardGeometry.MainLead(FilmCardTier.Large, false), DesignTokens.FilmListPadTop)
            && Near(FilmCardGeometry.MainTrail(FilmCardTier.Large, false), DesignTokens.FilmListPadBottom));
        c.True("手机形态主轴内边距两向两端取手机行内间距令牌",
            Near(FilmCardGeometry.MainLead(FilmCardTier.Small, true), phoneInset)
            && Near(FilmCardGeometry.MainTrail(FilmCardTier.Small, true), phoneInset)
            && Near(FilmCardGeometry.MainLead(FilmCardTier.Small, false), phoneInset)
            && Near(FilmCardGeometry.MainTrail(FilmCardTier.Small, false), phoneInset)
            && Near(FilmCardGeometry.MainLead(FilmCardTier.Large, true, phone: true), phoneInset));
        c.True("宽形态交叉轴内边距两向两侧取胶片列表内边距与居中内边距",
            Near(FilmCardGeometry.CrossLead(FilmCardTier.Large, true), DesignTokens.FilmListPadTop)
            && Near(FilmCardGeometry.CrossTrail(FilmCardTier.Large, true), DesignTokens.FilmListPadBottom)
            && Near(FilmCardGeometry.CrossLead(FilmCardTier.Large, false), centeredInset)
            && Near(FilmCardGeometry.CrossTrail(FilmCardTier.Large, false), centeredInset));
        c.True("手机形态交叉轴内边距两向两侧取手机行内间距令牌",
            Near(FilmCardGeometry.CrossLead(FilmCardTier.Small, true), phoneInset)
            && Near(FilmCardGeometry.CrossTrail(FilmCardTier.Small, true), phoneInset)
            && Near(FilmCardGeometry.CrossLead(FilmCardTier.Small, false), phoneInset)
            && Near(FilmCardGeometry.CrossTrail(FilmCardTier.Small, false), phoneInset)
            && Near(FilmCardGeometry.CrossLead(FilmCardTier.Large, true, phone: true), phoneInset));

        double largeHorizontal = FilmCardGeometry.BandThickness(FilmCardTier.Large, true);
        double largeVertical = FilmCardGeometry.BandThickness(FilmCardTier.Large, false);
        c.True("宽形态大档带厚等于卡片对应轴加两侧内边距且与主屏分区一致",
            Near(largeHorizontal, largeHeight + DesignTokens.FilmListPadTop + DesignTokens.FilmListPadBottom)
            && Near(largeVertical, largeWidth + centeredInset * 2)
            && Near(largeHorizontal, MainScreenLayout.FilmstripBand)
            && Near(largeVertical, MainScreenLayout.FileBarContentWidth),
            $"横 {largeHorizontal}，纵 {largeVertical}");
        double smallHorizontal = FilmCardGeometry.BandThickness(FilmCardTier.Small, true);
        double smallVertical = FilmCardGeometry.BandThickness(FilmCardTier.Small, false);
        double largePhoneHorizontal = FilmCardGeometry.BandThickness(FilmCardTier.Large, true, phone: true);
        double largePhoneVertical = FilmCardGeometry.BandThickness(FilmCardTier.Large, false, phone: true);
        c.True("手机形态带厚等于卡片对应轴加两倍行内间距",
            Near(smallHorizontal, smallHeight + phoneInset * 2)
            && Near(smallVertical, smallWidth + phoneInset * 2)
            && Near(largePhoneHorizontal, largeHeight + phoneInset * 2)
            && Near(largePhoneVertical, largeWidth + phoneInset * 2),
            $"小档横 {smallHorizontal}，纵 {smallVertical}");

        c.True("步长为卡片对应轴尺寸加显式间距",
            Near(FilmCardGeometry.Step(FilmCardTier.Large, true), largeWidth + largeSpacing)
            && Near(FilmCardGeometry.Step(FilmCardTier.Large, false), largeHeight + largeSpacing)
            && Near(FilmCardGeometry.Step(FilmCardTier.Small, true), smallWidth + smallSpacing)
            && Near(FilmCardGeometry.Step(FilmCardTier.Small, false), smallHeight + smallSpacing));
    }

    private static void RunLargeMatchesLegacy(Checks c)
    {
        c.Section("大档与旧胶片几何逐位一致");
        int[] counts = [0, 1, 3, 40];
        double[] viewports = [300, 1024, 2000];
        foreach (bool horizontal in new[] { false, true })
        {
            string axis = horizontal ? "横排" : "竖排";
            var steps = new List<string>();
            var starts = new List<string>();
            var docs = new List<string>();
            var frames = new List<string>();
            foreach (int count in counts)
            foreach (double viewport in viewports)
            {
                string label = $"{count} 项 / 视口 {viewport}";

                double legacyStep = FilmstripGeometry.Step(horizontal);
                double step = FilmCardGeometry.Step(FilmCardTier.Large, horizontal);
                if (!Near(step, legacyStep)) steps.Add($"{label}：{step} ≠ {legacyStep}");

                double legacyDocWidth = FilmstripGeometry.ContentSize(horizontal, viewport, 400, count).Width;
                double legacyStart = FilmstripGeometry.ItemStart(horizontal, legacyDocWidth, count);
                double start = FilmCardGeometry.ItemStart(FilmCardTier.Large, horizontal, legacyDocWidth, count);
                if (!Near(start, legacyStart)) starts.Add($"{label}：{start} ≠ {legacyStart}");

                var legacyDoc = FilmstripGeometry.ContentSize(horizontal, viewport, 400, count);
                var doc = FilmCardGeometry.ContentSize(FilmCardTier.Large, horizontal, viewport, 400, count);
                if (!Near(doc.Width, legacyDoc.Width) || !Near(doc.Height, legacyDoc.Height))
                    docs.Add($"{label}：{doc.Width}×{doc.Height} ≠ {legacyDoc.Width}×{legacyDoc.Height}");

                for (int index = 0; index < Math.Max(1, count); index++)
                {
                    var legacyFrame = FilmstripGeometry.ItemFrame(horizontal, index, count, legacyDoc.Width);
                    var frame = FilmCardGeometry.ItemFrame(FilmCardTier.Large, horizontal, index, count, legacyDoc.Width);
                    if (!Near(frame.X, legacyFrame.X) || !Near(frame.Y, legacyFrame.Y)
                        || !Near(frame.Width, legacyFrame.Width) || !Near(frame.Height, legacyFrame.Height))
                    {
                        frames.Add($"{label} #{index}：{Rect(frame)} ≠ {Rect(legacyFrame)}");
                        break;
                    }
                }
            }

            string detail = string.Join("；", steps.Concat(starts).Concat(docs).Concat(frames));
            c.True($"{axis}大档步长与旧几何一致（0/1/3/40 项 × 300/1024/2000）", steps.Count == 0, detail);
            c.True($"{axis}大档首项起点与旧几何一致（0/1/3/40 项 × 300/1024/2000）", starts.Count == 0, detail);
            c.True($"{axis}大档文档尺寸与旧几何一致（0/1/3/40 项 × 300/1024/2000）", docs.Count == 0, detail);
            c.True($"{axis}大档全部卡片矩形与旧几何一致（0/1/3/40 项 × 300/1024/2000）", frames.Count == 0, detail);
        }

        int wideCount = 8;
        double largeBand = FilmCardGeometry.BandThickness(FilmCardTier.Large, true);
        var wideDoc = FilmCardGeometry.ContentSize(FilmCardTier.Large, true, 300, largeBand, wideCount);
        double expectedWideWidth = wideCount * FilmCardGeometry.Step(FilmCardTier.Large, true)
            - FilmCardGeometry.Spacing(FilmCardTier.Large)
            + FilmCardGeometry.MainLead(FilmCardTier.Large, true)
            + FilmCardGeometry.MainTrail(FilmCardTier.Large, true);
        c.True("大档横向文档长等于步长累计减末间距加两端内边距，高等于带厚",
            Near(wideDoc.Width, expectedWideWidth) && Near(wideDoc.Height, largeBand),
            $"{wideDoc.Width}×{wideDoc.Height}");
        int startCount = 4;
        double narrowDoc = FilmCardGeometry.MainLead(FilmCardTier.Large, true) * 2;
        double expectedStart = FilmCardGeometry.MainLead(FilmCardTier.Large, true);
        c.True("大档横向首项在窄文档内退回主轴前导内边距",
            Near(FilmCardGeometry.ItemStart(FilmCardTier.Large, true, narrowDoc, startCount), expectedStart),
            FilmCardGeometry.ItemStart(FilmCardTier.Large, true, narrowDoc, startCount).ToString("0.##"));
    }

    private static void RunTierResolution(Checks c)
    {
        c.Section("胶片卡片选档");
        double horizontalThreshold = 2 * DesignTokens.ShellPhoneRowInset
            + FilmCardGeometry.MinVisible * FilmCardGeometry.Step(FilmCardTier.Large, true);
        double verticalThreshold = 2 * DesignTokens.ShellPhoneRowInset
            + FilmCardGeometry.MinVisible * FilmCardGeometry.Step(FilmCardTier.Large, false);
        c.True("横向正好达阈值用大档",
            FilmCardGeometry.ResolveTier(horizontalThreshold, true) == FilmCardTier.Large);
        c.True("横向略低于阈值用小档",
            FilmCardGeometry.ResolveTier(horizontalThreshold - .01, true) == FilmCardTier.Small);
        c.True("横向略高于阈值用大档",
            FilmCardGeometry.ResolveTier(horizontalThreshold + .01, true) == FilmCardTier.Large);
        c.True("纵向正好达阈值用大档",
            FilmCardGeometry.ResolveTier(verticalThreshold, false) == FilmCardTier.Large);
        c.True("纵向略低于阈值用小档",
            FilmCardGeometry.ResolveTier(verticalThreshold - .01, false) == FilmCardTier.Small);
        c.True("纵向略高于阈值用大档",
            FilmCardGeometry.ResolveTier(verticalThreshold + .01, false) == FilmCardTier.Large);
        c.True("手机竖屏 402 宽用小档", FilmCardGeometry.ResolveTier(402, true) == FilmCardTier.Small);
        c.True("iPad 1024 宽横排用大档", FilmCardGeometry.ResolveTier(1024, true) == FilmCardTier.Large);
        c.True("iPad 768 竖排用大档", FilmCardGeometry.ResolveTier(768, false) == FilmCardTier.Large);
        c.True("长度为 0 用小档", FilmCardGeometry.ResolveTier(0, true) == FilmCardTier.Small);
    }

    private static void RunCapacity(Checks c)
    {
        c.Section("胶片条可见容量");
        var portrait = new[] { 390d, 402d, 440d };
        var capacities = new List<string>();
        bool atLeastFive = true;
        foreach (double width in portrait)
        {
            int capacity = FilmCardGeometry.VisibleCapacity(width, FilmCardTier.Small, true);
            atLeastFive &= capacity >= FilmCardGeometry.MinVisible;
            capacities.Add($"{width}→{capacity}");
        }
        c.True("小档横排在 390/402/440 宽下端仍可见至少 5 张", atLeastFive, string.Join("，", capacities));

        capacities.Clear();
        atLeastFive = true;
        foreach (double height in portrait)
        {
            int capacity = FilmCardGeometry.VisibleCapacity(height, FilmCardTier.Small, false);
            atLeastFive &= capacity >= FilmCardGeometry.MinVisible;
            capacities.Add($"{height}→{capacity}");
        }
        c.True("小档竖排在 390/402/440 高下端仍可见至少 5 张", atLeastFive, string.Join("，", capacities));

        double smallStepHorizontal = FilmCardGeometry.Step(FilmCardTier.Small, true);
        double smallStepVertical = FilmCardGeometry.Step(FilmCardTier.Small, false);
        int narrowVertical = FilmCardGeometry.VisibleCapacity(375, FilmCardTier.Small, false);
        c.True("小档竖排在 375 高端可见容量等于长度除以步长向下取整",
            narrowVertical == (int)Math.Floor(375 / smallStepVertical), "实际 " + narrowVertical);
        int narrowHorizontal = FilmCardGeometry.VisibleCapacity(375, FilmCardTier.Small, true);
        c.True("小档横排在 375 宽端可见容量等于长度除以步长向下取整",
            narrowHorizontal == (int)Math.Floor(375 / smallStepHorizontal), "实际 " + narrowHorizontal);

        c.True("大档横向 500 可见容量等于长度除以步长向下取整",
            FilmCardGeometry.VisibleCapacity(500, FilmCardTier.Large, true)
                == (int)Math.Floor(500 / FilmCardGeometry.Step(FilmCardTier.Large, true)));
        c.True("大档纵向 735 可见容量等于长度除以步长向下取整",
            FilmCardGeometry.VisibleCapacity(735, FilmCardTier.Large, false)
                == (int)Math.Floor(735 / FilmCardGeometry.Step(FilmCardTier.Large, false)));
        c.True("小档横排 402 可见容量等于长度除以步长向下取整",
            FilmCardGeometry.VisibleCapacity(402, FilmCardTier.Small, true)
                == (int)Math.Floor(402 / smallStepHorizontal),
            "实际 " + FilmCardGeometry.VisibleCapacity(402, FilmCardTier.Small, true));
        c.Equal("长度为 0 时容量为 0", 0, FilmCardGeometry.VisibleCapacity(0, FilmCardTier.Small, true));
    }

    private static void RunSmallFrames(Checks c)
    {
        c.Section("小档列表几何");
        double smallWidth = FilmCardGeometry.Width(FilmCardTier.Small);
        double smallHeight = FilmCardGeometry.Height(FilmCardTier.Small);
        double smallSpacing = FilmCardGeometry.Spacing(FilmCardTier.Small);
        double smallStepHorizontal = FilmCardGeometry.Step(FilmCardTier.Small, true);
        double smallStepVertical = FilmCardGeometry.Step(FilmCardTier.Small, false);
        double mainLeadVertical = FilmCardGeometry.MainLead(FilmCardTier.Small, false);
        double crossLeadHorizontal = FilmCardGeometry.CrossLead(FilmCardTier.Small, true);
        double smallBand = FilmCardGeometry.BandThickness(FilmCardTier.Small, true);

        double verticalBandwidth = DesignTokens.FilmThumbSize;
        var verticalFrame = FilmCardGeometry.ItemFrame(FilmCardTier.Small, false, 0, 4, verticalBandwidth);
        c.True($"小档竖排在 {verticalBandwidth} 带宽内交叉轴居中",
            Near(verticalFrame.X, (verticalBandwidth - smallWidth) / 2)
            && Near(verticalFrame.Width, smallWidth) && Near(verticalFrame.Height, smallHeight),
            Rect(verticalFrame));
        c.True("小档竖排首项顶边为主轴前导内边距", Near(verticalFrame.Y, mainLeadVertical),
            verticalFrame.Y.ToString("0.##"));

        var second = FilmCardGeometry.ItemFrame(FilmCardTier.Small, false, 1, 4, verticalBandwidth);
        c.True("小档竖排步长为卡片高加显式间距", Near(second.Y, mainLeadVertical + smallStepVertical),
            second.Y.ToString("0.##"));

        var horizontalFrame = FilmCardGeometry.ItemFrame(FilmCardTier.Small, true, 0, 4, 92);
        c.True("小档横排在 92 带宽内交叉轴起点为行内间距、高为卡片高",
            Near(horizontalFrame.Y, crossLeadHorizontal) && Near(horizontalFrame.Height, smallHeight),
            Rect(horizontalFrame));
        const int centeredCount = 4;
        const double centeredWidth = 400;
        var centeredFrame = FilmCardGeometry.ItemFrame(FilmCardTier.Small, true, 0, centeredCount, centeredWidth);
        c.True("小档横排 4 项在 400 宽内整组居中（含显式间距）",
            Near(centeredFrame.X,
                (centeredWidth - (centeredCount * smallStepHorizontal - smallSpacing)) / 2),
            centeredFrame.X.ToString("0.##"));
        var clampedFrame = FilmCardGeometry.ItemFrame(FilmCardTier.Small, true, 0, 6, 92);
        c.True("小档横排放不下时首项退回主轴前导内边距",
            Near(clampedFrame.X, FilmCardGeometry.MainLead(FilmCardTier.Small, true)),
            clampedFrame.X.ToString("0.##"));

        var smallDoc = FilmCardGeometry.ContentSize(FilmCardTier.Small, true, 402, smallBand, 6);
        c.True("小档 6 项横排文档覆盖视口宽且高为带厚",
            Near(smallDoc.Width, 402) && Near(smallDoc.Height, smallBand),
            $"{smallDoc.Width}×{smallDoc.Height}");
        const int longCount = 10;
        var longDoc = FilmCardGeometry.ContentSize(FilmCardTier.Small, true, 402, smallBand, longCount);
        double expectedLongDocWidth = longCount * smallStepHorizontal - smallSpacing
            + FilmCardGeometry.MainLead(FilmCardTier.Small, true)
            + FilmCardGeometry.MainTrail(FilmCardTier.Small, true);
        c.True("小档 10 项横排文档长等于步长累计减末间距加两端内边距",
            Near(longDoc.Width, expectedLongDocWidth), longDoc.Width.ToString("0.##"));

        double longStart = FilmCardGeometry.ItemStart(FilmCardTier.Small, true, longDoc.Width, longCount);
        int expectedFirst = Math.Max(0, (int)Math.Floor((0 - longStart) / smallStepHorizontal));
        int expectedLast = Math.Min(longCount - 1, (int)Math.Floor((402 - longStart) / smallStepHorizontal));
        var (first, last) = FilmstripGeometry.VisibleRange(
            longCount, longStart, smallStepHorizontal, 0, 402);
        c.True("小档复用旧可见范围：402 宽内按首项起点与步长覆盖首末项",
            first == expectedFirst && last == expectedLast, $"{first}–{last}");

        VerifyNameAndFormatTags(c);
    }

    private static void VerifyNameAndFormatTags(Checks c)
    {
        c.Section("FILM-05 卡片文件名主体与行内格式标签自适应排版");
        Func<string, double> measureName = text => text.Length * 6.0;
        Func<string, double> measureTag = text => text.Length * 3.5;

        // 1. 单文件：完整 → 单字母 → 仅完整文件名 → 尾部省略
        var fullSingle = FilmCardNameLayout.Resolve(FilmCardTier.Large, "DSC01234", ["JPG"], measureName, measureTag);
        c.Equal("单文件常规宽度使用完整标签", FilmCardTagMode.Full, fullSingle.TagMode);
        c.True("单文件完整标签文案为 JPG", fullSingle.Tags.Select(t => t.Text).SequenceEqual(["JPG"]));
        c.True("单文件整体在槽内水平居中",
            Near(fullSingle.StemX, (DesignTokens.FilmCardNameWidth - fullSingle.TotalWidth) / 2));
        c.True("行内标签垂直居中于文件名行",
            Near(fullSingle.Tags[0].Y, (DesignTokens.FilmCardNameHeight - DesignTokens.FilmCardFormatTagHeight) / 2));

        var abbrSingle = FilmCardNameLayout.Resolve(FilmCardTier.Large, "12345678901", ["JPG"], measureName, measureTag);
        c.Equal("完整标签超宽降级为单字母标签", FilmCardTagMode.Abbreviated, abbrSingle.TagMode);
        c.True("单字母标签文案为 J", abbrSingle.Tags.Select(t => t.Text).SequenceEqual(["J"]));
        c.True("单字母标签宽度不小于最小宽", abbrSingle.Tags[0].Width >= DesignTokens.FilmCardFormatTagMinWidth - Epsilon);

        var stemOnly = FilmCardNameLayout.Resolve(FilmCardTier.Large, "1234567890123", ["JPG"], measureName, measureTag);
        c.Equal("单字母也超宽时隐藏标签", FilmCardTagMode.None, stemOnly.TagMode);
        c.Equal("隐藏标签时无标签项", 0, stemOnly.Tags.Count);
        c.True("主体自身不超宽时不省略", !stemOnly.TruncateStem);

        var truncated = FilmCardNameLayout.Resolve(FilmCardTier.Large, "123456789012345", ["JPG"], measureName, measureTag);
        c.Equal("主体超宽时隐藏标签", FilmCardTagMode.None, truncated.TagMode);
        c.True("主体自身超宽才尾部省略", truncated.TruncateStem);
        c.True("省略态占满文件名槽宽", Near(truncated.StemX, 0) && Near(truncated.StemWidth, DesignTokens.FilmCardNameWidth));

        // 2. 同名合并组：完整并排 → 按常用组合选择紧凑单标签或首字母并排 → 隐藏
        var mergedFull = FilmCardNameLayout.Resolve(FilmCardTier.Large, "A001", ["JPG", "RAW"], measureName, measureTag);
        c.Equal("短名合并组完整并排", FilmCardTagMode.Full, mergedFull.TagMode);
        c.True("完整并排顺序随优先级", mergedFull.Tags.Select(t => t.Text).SequenceEqual(["JPG", "RAW"]));

        var mergedCompactDirect = FilmCardNameLayout.Resolve(FilmCardTier.Large, "DSC012345", ["JPG", "RAW"], measureName, measureTag);
        c.Equal("常用组合完整标签超宽后直接紧凑单标签", FilmCardTagMode.Compact, mergedCompactDirect.TagMode);
        c.True("常用组合紧凑档仅含 J+R", mergedCompactDirect.Tags.Select(t => t.Text).SequenceEqual(["J+R"]));

        var nonCommonAbbr = FilmCardNameLayout.Resolve(FilmCardTier.Large, "DSC012345", ["JPG", "PNG"], measureName, measureTag);
        c.Equal("非常用组合完整标签超宽后直接首字母并排", FilmCardTagMode.Abbreviated, nonCommonAbbr.TagMode);
        c.True("非常用组合首字母为 J、P", nonCommonAbbr.Tags.Select(t => t.Text).SequenceEqual(["J", "P"]));

        Func<string, double> compactStemWidth = _ => 61.5;
        var mergedCompactJr = FilmCardNameLayout.Resolve(FilmCardTier.Large, "DSC0123456", ["JPG", "RAW"], compactStemWidth, measureTag);
        c.Equal("常用组合较窄槽仍使用紧凑单标签", FilmCardTagMode.Compact, mergedCompactJr.TagMode);
        c.True("JPG 优先输出 J+R", mergedCompactJr.Tags.Select(t => t.Text).SequenceEqual(["J+R"]));

        var mergedCompactRj = FilmCardNameLayout.Resolve(FilmCardTier.Large, "DSC0123456", ["RAW", "JPG"], compactStemWidth, measureTag);
        c.Equal("RAW 优先命中常用紧凑单标签", FilmCardTagMode.Compact, mergedCompactRj.TagMode);
        c.True("RAW 优先输出 R+J", mergedCompactRj.Tags.Select(t => t.Text).SequenceEqual(["R+J"]));

        var mergedCompactRh = FilmCardNameLayout.Resolve(FilmCardTier.Large, "DSC0123456", ["RAW", "HEIF"], compactStemWidth, measureTag);
        c.Equal("RAW+HEIF 命中常用紧凑单标签", FilmCardTagMode.Compact, mergedCompactRh.TagMode);
        c.True("RAW 优先输出 R+H", mergedCompactRh.Tags.Select(t => t.Text).SequenceEqual(["R+H"]));

        var nonCommon = FilmCardNameLayout.Resolve(FilmCardTier.Large, "DSC0123456", ["JPG", "PNG"], compactStemWidth, measureTag);
        c.Equal("非常用双格式首字母并排超宽后隐藏", FilmCardTagMode.None, nonCommon.TagMode);
        c.True("非常用双格式隐藏标签时仍完整显示主体", !nonCommon.TruncateStem);

        // 3. 小档卡片与无格式文件
        var smallFull = FilmCardNameLayout.Resolve(FilmCardTier.Small, "P001", ["PNG"], measureName, measureTag);
        c.Equal("小档短名支持完整标签", FilmCardTagMode.Full, smallFull.TagMode);
        c.True("小档标签垂直居中", Near(smallFull.Tags[0].Y,
            (DesignTokens.FilmCardSmallNameHeight - DesignTokens.FilmCardSmallFormatTagHeight) / 2));

        var noFormat = FilmCardNameLayout.Resolve(FilmCardTier.Large, "README", Array.Empty<string>(), measureName, measureTag);
        c.Equal("无格式列表不显示标签", FilmCardTagMode.None, noFormat.TagMode);
        c.True("无格式列表主体完整居中", !noFormat.TruncateStem);
    }

    private static bool Near(double first, double second) => Math.Abs(first - second) <= Epsilon;

    private static string Rect((double X, double Y, double Width, double Height) rect)
        => $"({rect.X:0.##},{rect.Y:0.##},{rect.Width:0.##}×{rect.Height:0.##})";
}
