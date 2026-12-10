using System.Xml;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Storage;
using XmpCore;

namespace PhotoViewer.Core.Platform;

/// <summary>
/// 操作结果提示条与失败文案组合器（STATE-03 / COPY-03 / COPY-06）。
/// 统一采用三段结构：<c>问题动作：对象（可求证原因）[，解决方法或现状补充]</c>；四端只负责显示。
/// </summary>
public static class StatusMessages
{
    /// <summary>选择器或外部打开没有可用对象名时的占位。</summary>
    public static string UnnamedTarget => Strings.Status.UnnamedTarget;

    /// <summary>内存压力自动关闭雾天增强。</summary>
    public static string EnhanceClosedForMemory => Strings.Status.EnhanceClosedForMemory;

    /// <summary>父目录不可读时仅刷新当前照片。</summary>
    public static string SinglePhotoRefreshed => Strings.Status.SinglePhotoRefreshed;

    /// <summary>当前文件夹不可用持续状态。</summary>
    public static string FolderUnavailable => Strings.Status.FolderUnavailable;

    /// <summary>重新打开文件夹按钮文案。</summary>
    public static string ReopenFolder => Strings.Status.ReopenFolder;

    public static string PresentationFailed(string? fileName, string? reason = null, string? advice = null)
        => Compose(Strings.Action.Present, fileName, reason, advice);

    /// <summary>星级写回失败；部分文件未能恢复时明确相关文件的星级可能不一致。</summary>
    public static string RatingWriteFailed(string fileName, string? reason = null, bool partial = false, string? advice = null)
    {
        string action = partial ? Strings.Action.PartialRating : Strings.Action.WriteRating;
        string? normalizedAdvice = advice;
        if (partial && string.IsNullOrWhiteSpace(normalizedAdvice) && !string.IsNullOrWhiteSpace(reason)
            && !reason.Contains(Strings.Advice.PartialRatingInconsistent, StringComparison.Ordinal)
            && !reason.Contains(Strings.Advice.PartialRatingInconsistentCheck, StringComparison.Ordinal))
        {
            normalizedAdvice = Strings.Advice.PartialRatingInconsistent;
        }
        return Compose(action, fileName, WithoutRepeatedTarget(fileName, reason), normalizedAdvice);
    }

    /// <summary>原文件已保存，但同步星级数据库失败。</summary>
    public static string RatingDatabaseSyncFailed(string? fileName, string? reason = null)
        => Compose(Strings.Action.SyncRatingDatabase, fileName, reason, Strings.Advice.OriginalFileSaved);

    /// <summary>屏上已有代理时全分辨率升级失败。</summary>
    public static string FullLoadFailed(string fileName, string? reason = null, string? advice = null)
        => Compose(Strings.Action.LoadFull, fileName, reason, advice);

    /// <summary>移动端分享失败。</summary>
    public static string ShareFailed(string? fileName, string? reason = null, string? advice = null)
        => Compose(Strings.Action.Share, fileName, reason, advice);

    /// <summary>主图中央解码失败时的详情行（标题已固定为「无法打开该图片」，不再重复动作前缀）。</summary>
    public static string DecodeFailedDetail(string? fileName, string? reason = null, string? advice = null)
    {
        string subject = string.IsNullOrWhiteSpace(fileName) ? UnnamedTarget : fileName.Trim();
        string detail = WithoutRepeatedTarget(subject, reason)?.Trim() ?? string.Empty;
        string extra = advice?.Trim() ?? string.Empty;
        if (detail.Length > 0 && extra.Length > 0)
            return Strings.Pattern.DetailTargetReasonAdvice(subject, detail, extra);
        if (detail.Length > 0)
            return Strings.Pattern.DetailTargetReason(subject, detail);
        if (extra.Length > 0)
            return Strings.Pattern.DetailTargetAdvice(subject, extra);
        return subject;
    }

    /// <summary>打开文件夹失败。</summary>
    public static string FolderOpenFailed(string folderName, string? reason = null, string? advice = null)
        => Compose(Strings.Action.OpenFolder, folderName, reason, advice);

    /// <summary>打开文件夹失败（直接按异常提取原因与建议）。</summary>
    public static string FolderOpenFailed(string folderName, Exception exception)
    {
        var (reason, advice) = ReasonAndAdviceFor(exception);
        return FolderOpenFailed(folderName, reason, advice);
    }

    /// <summary>打开文件（含选择器、外部打开、拖入）失败。</summary>
    public static string OpenFailed(string? name, string? reason = null, string? advice = null)
        => Compose(Strings.Action.OpenFile, name, reason, advice);

    /// <summary>打开文件失败（直接按异常提取原因与建议）。</summary>
    public static string OpenFailed(string? name, Exception exception)
    {
        var (reason, advice) = ReasonAndAdviceFor(exception);
        return OpenFailed(name, reason, advice);
    }

    /// <summary>无具体文件/目录对象时的三段式失败文案。</summary>
    public static string PlainFailed(string action, string? reason = null, string? advice = null)
    {
        string detail = reason?.Trim() ?? string.Empty;
        string extra = advice?.Trim() ?? string.Empty;
        if (detail.Length > 0 && extra.Length > 0)
            return Strings.Pattern.FailurePlainReasonAdvice(action, detail, extra);
        if (detail.Length > 0)
            return Strings.Pattern.FailurePlainReason(action, detail);
        if (extra.Length > 0)
            return Strings.Pattern.FailurePlainAdvice(action, extra);
        return action;
    }

    /// <summary>把底层异常归类为可显示的原因与可选建议；完整异常仍由调用方写日志。</summary>
    public static (string Reason, string? Advice) ReasonAndAdviceFor(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is AggregateException { InnerExceptions.Count: 1 } aggregate)
            exception = aggregate.InnerExceptions[0];

        return exception switch
        {
            UserFacingException user => (user.Message, user.Advice),
            StorageException storage => StorageReasonAndAdvice(storage),
            OperationCanceledException => (Strings.Reason.Canceled, null),
            UnauthorizedAccessException => (Strings.Reason.AccessDenied, null),
            FileNotFoundException or DirectoryNotFoundException => (Strings.Reason.NotFound, null),
            PathTooLongException => (Strings.Reason.PathTooLong, null),
            XmlException or XmpException => (Strings.Reason.XmpInvalid, null),
            InvalidDataException => (Strings.Reason.FileCorrupted, null),
            IOException => (Strings.Reason.IoError, null),
            NotSupportedException => (Strings.Reason.StorageUnsupported, null),
            OutOfMemoryException => (Strings.Reason.OutOfMemory, null),
            DllNotFoundException or BadImageFormatException => (Strings.Reason.ComponentUnavailable, null),
            _ => (Strings.Reason.Unknown, null),
        };
    }

    /// <summary>把底层异常归类为可显示的原因；完整异常仍由调用方写日志。</summary>
    public static string ReasonFor(Exception exception)
        => ReasonAndAdviceFor(exception).Reason;

    private static (string Reason, string? Advice) StorageReasonAndAdvice(StorageException exception)
    {
        if (exception.Error == StorageError.IoError)
            return exception.InnerException is { } inner ? ReasonAndAdviceFor(inner) : (Strings.Reason.IoError, null);

        // COPY-06：经由 StorageException.From 包装底层异常时，不透传中间操作拼装串，统一按 StorageError 归类。
        if (exception.InnerException == null && !string.IsNullOrWhiteSpace(exception.Message))
        {
            string? explicitAdvice = exception.Error switch
            {
                StorageError.AccessRevoked => Strings.Advice.Reselect,
                StorageError.ChangedExternally => Strings.Advice.Retry,
                _ => null,
            };
            return (exception.Message, explicitAdvice);
        }

        return exception.Error switch
        {
            StorageError.AccessDenied => (Strings.Reason.AccessOrWriteDenied, null),
            StorageError.AccessRevoked => (Strings.Reason.AccessRevoked, Strings.Advice.Reselect),
            StorageError.ReadOnly => (Strings.Reason.ReadOnly, null),
            StorageError.NotSeekable => (Strings.Reason.StorageNoDirectModify, null),
            StorageError.Unsupported => (Strings.Reason.StorageUnsupported, null),
            StorageError.ObjectGone => (Strings.Reason.ObjectGone, null),
            StorageError.ChangedExternally => (Strings.Reason.ChangedExternally, Strings.Advice.Retry),
            StorageError.InvalidName => (Strings.Reason.InvalidName, null),
            _ => (Strings.Reason.IoError, null),
        };
    }

    private static string? WithoutRepeatedTarget(string fileName, string? reason)
    {
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(reason))
            return reason;

        if (reason.StartsWith(fileName + " ", StringComparison.Ordinal)
            || reason.StartsWith(fileName + "\u2009", StringComparison.Ordinal)
            || reason.StartsWith(fileName + "：", StringComparison.Ordinal)
            || reason.StartsWith(fileName + ":", StringComparison.Ordinal))
        {
            return reason[(fileName.Length + 1)..].TrimStart();
        }

        if (reason.StartsWith(fileName, StringComparison.Ordinal) && reason.Length > fileName.Length)
        {
            char next = reason[fileName.Length];
            if (next >= '\u4E00' && next <= '\u9FFF')
                return reason[fileName.Length..];
        }

        return reason;
    }

    private static string Compose(string action, string? target, string? reason, string? advice)
    {
        string subject = string.IsNullOrWhiteSpace(target) ? UnnamedTarget : target.Trim();
        string detail = WithoutRepeatedTarget(subject, reason)?.Trim() ?? string.Empty;
        string extra = advice?.Trim() ?? string.Empty;
        if (detail.Length > 0 && extra.Length > 0)
            return Strings.Pattern.FailureTargetReasonAdvice(action, subject, detail, extra);
        if (detail.Length > 0)
            return Strings.Pattern.FailureTargetReason(action, subject, detail);
        if (extra.Length > 0)
            return Strings.Pattern.FailureTargetAdvice(action, subject, extra);
        return Strings.Pattern.FailureTarget(action, subject);
    }
}
