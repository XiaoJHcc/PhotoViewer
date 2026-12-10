namespace PhotoViewer.Core.Platform;

/// <summary>消息已经按用户可读语言编写、可直接作为操作失败原因（及可选建议）展示的异常。</summary>
public sealed class UserFacingException : Exception
{
    public UserFacingException(string message, string? advice = null) : base(message)
    {
        Advice = advice;
    }

    public UserFacingException(string message, Exception innerException, string? advice = null)
        : base(message, innerException)
    {
        Advice = advice;
    }

    /// <summary>可选的解决方法或现状补充，在展示时置于括号原因之后。</summary>
    public string? Advice { get; }
}
