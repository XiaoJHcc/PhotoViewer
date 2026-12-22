namespace PhotoViewer.Core.RawDevelopSession;

public enum RawDevelopSessionError
{
    NoOpenFile,
    ReadOnlyPreview,
    RemoteWriteNotAllowed,
    SidecarWriteUnsupported,
    MaterializerRequired,
    ExportBlockedByAiDenoise,
    BaselineUnavailable,
    UnsupportedRecipeChanges,
}

/// <summary>RAW 调色会话领域异常：调用方按 <see cref="Error"/> 做分支与受控文案映射，不解析消息文本。</summary>
public sealed class RawDevelopSessionException : Exception
{
    public RawDevelopSessionException(RawDevelopSessionError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public RawDevelopSessionError Error { get; }
}

/// <summary>
/// 当前源文件对调色会话的支持画像：区分专有 RAW sidecar 写范围（EXIF-06）、原始文件是否 LocalFast 本机引用与实际 sidecar 写能力。
/// USB/NetworkFile/远端物化文件即使提供本机路径也不视为本地可写，<see cref="CanWriteSidecar"/> 恒为 false。
/// </summary>
public sealed record RawDevelopSupport(
    bool IsProprietaryRaw,
    bool IsLocalSource,
    bool CanWriteSidecar)
{
    public static RawDevelopSupport None { get; } = new(false, false, false);
}
