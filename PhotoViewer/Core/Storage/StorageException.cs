using PhotoViewer.Core.Design;

namespace PhotoViewer.Core.Storage;

public enum StorageError
{
    AccessDenied,
    AccessRevoked,
    ReadOnly,
    NotSeekable,
    Unsupported,
    ObjectGone,
    ChangedExternally,
    InvalidName,
    IoError,
}

public sealed class StorageException : IOException
{
    public StorageException(StorageError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
        Data["pv.error_code"] = error;
    }

    public StorageError Error { get; }

    public static StorageException Unsupported(string operation) =>
        new(StorageError.Unsupported, Strings.Reason.StorageOperationUnsupported(operation));

    public static StorageException NotSeekable() =>
        new(StorageError.NotSeekable, Strings.Reason.StorageNoDirectModify);

    public static StorageException ChangedExternally(string name) =>
        new(StorageError.ChangedExternally, Strings.Reason.FileChangedExternally(name));

    internal static bool IsAvailabilityFailure(Exception exception) => exception switch
    {
        StorageException storage => storage.Error is StorageError.AccessDenied or StorageError.AccessRevoked
            or StorageError.ObjectGone or StorageError.IoError,
        EndOfStreamException or PathTooLongException => false,
        IOException or UnauthorizedAccessException => true,
        _ => false,
    };

    public static StorageException From(Exception exception, string operation)
    {
        if (exception is StorageException storage) return storage;
        return exception switch
        {
            UnauthorizedAccessException => new StorageException(StorageError.AccessDenied, $"没有{operation}的权限", exception),
            FileNotFoundException or DirectoryNotFoundException => new StorageException(StorageError.ObjectGone, $"目标已不存在，无法{operation}", exception),
            NotSupportedException => new StorageException(StorageError.NotSeekable, $"当前存储不支持{operation}", exception),
            _ => new StorageException(StorageError.IoError, $"无法{operation}", exception),
        };
    }
}
