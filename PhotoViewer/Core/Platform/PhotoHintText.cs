using System.Globalization;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Core.Platform;

/// <summary>
/// 主图区空态/加载/失败提示文案（STATE-01/STATE-02/IMAGE-10/COPY-05）：四端共用同一套文案令牌，
/// 空态主标题是产品名，操作说明按桌面/触屏分列在副标题；分隔字单独拆出供原生富文本降低亮度。
/// 解码失败详情取会话 <see cref="Image.PhotoLoadSession.Error"/>；加载不带详情。
/// </summary>
public static class PhotoHintText
{
#if PHOTOVIEWER_DINO
    /// <summary>AI 版空态产品名主标题。</summary>
    public static string EmptyProductTitle => Strings.App.NameAi;
#else
    /// <summary>标准版空态产品名主标题。</summary>
    public static string EmptyProductTitle => Strings.App.NameStandard;
#endif

    /// <summary>桌面空态操作副标题。</summary>
    public static string EmptyDesktopDetail => Strings.Hint.EmptyDesktopPrefix + Strings.Hint.EmptySeparator + Strings.Hint.EmptyDesktopSuffix;

    /// <summary>触屏空态操作副标题。</summary>
    public static string EmptyTouchDetail => Strings.Hint.EmptyTouchPrefix + Strings.Hint.EmptySeparator + Strings.Hint.EmptyTouchSuffix;

    /// <summary>解码失败标题；具体原因放在详情行。</summary>
    public static string LoadErrorTitle => Strings.Hint.LoadErrorTitle;

    /// <summary>加载提示标题（只在共享会话越过延迟门槛后显示）。</summary>
    public static string LoadingTitle => Strings.Hint.Loading;

    /// <summary>
    /// 按失败 → 加载 → 首屏空态的优先级给出提示标题与详情。
    /// </summary>
    /// <param name="hasFile">当前是否有照片。</param>
    /// <param name="error">解码失败原因；空串/空白表示没有失败。</param>
    /// <param name="loadingVisible">共享会话的延迟加载态是否已可见。</param>
    /// <param name="touch">是否触屏平台（只影响空态副标题）。</param>
    /// <param name="showEmpty">文件源是否处于 OPEN-01 的首屏空态。</param>
    /// <returns>标题与详情；都不显示时两项均为空串。</returns>
    public static (string Title, string Detail) Resolve(bool hasFile, string? error, bool loadingVisible, bool touch, bool showEmpty)
    {
        if (!string.IsNullOrWhiteSpace(error)) return (LoadErrorTitle, error);
        if (loadingVisible) return (LoadingTitle, string.Empty);
        if (!hasFile && showEmpty) return (EmptyProductTitle, touch ? EmptyTouchDetail : EmptyDesktopDetail);
        return (string.Empty, string.Empty);
    }

    /// <summary>把空态副标题拆成普通文字、分隔字与普通文字，供各端只对分隔字使用三级文字色。</summary>
    /// <param name="touch">是否触屏平台。</param>
    public static (string Prefix, string Separator, string Suffix) EmptyDetailParts(bool touch)
        => touch
            ? (Strings.Hint.EmptyTouchPrefix, Strings.Hint.EmptySeparator, Strings.Hint.EmptyTouchSuffix)
            : (Strings.Hint.EmptyDesktopPrefix, Strings.Hint.EmptySeparator, Strings.Hint.EmptyDesktopSuffix);
}

/// <summary>拍摄时间格式：悬停提示用完整格式（FILM-05），星级弹窗时间行用短格式（RATING-04）。</summary>
public static class ShotTimeText
{
    /// <summary>完整拍摄时间格式（含时区偏移）。</summary>
    public const string Format = "yyyy-MM-dd HH:mm:ss zzz";

    /// <summary>短拍摄时间格式（月日时分，不含年份与时区）。</summary>
    public const string ShortFormat = "MM-dd HH:mm";

    /// <summary>按 <see cref="Format"/> 格式化；没有拍摄时间时返回 null。</summary>
    /// <param name="photoDate">拍摄时间。</param>
    /// <returns>格式化文本；null 输入返回 null。</returns>
    public static string? FormatShotTime(DateTimeOffset? photoDate)
        => photoDate?.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>
    /// 按 <see cref="ShortFormat"/> 格式化星级弹窗的时间行（RATING-04）。
    /// 取照片自身偏移对应的当地钟面时间，不做时区转换；固定 InvariantCulture，
    /// 不随系统区域的日历（如佛历、回历）或时间分隔符改变。
    /// </summary>
    /// <param name="photoDate">拍摄时间。</param>
    /// <returns>格式化文本；null 输入返回 null。</returns>
    public static string? FormatShortShotTime(DateTimeOffset? photoDate)
        => photoDate?.ToString(ShortFormat, CultureInfo.InvariantCulture);
}
