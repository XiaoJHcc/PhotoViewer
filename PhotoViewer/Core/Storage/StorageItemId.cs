namespace PhotoViewer.Core.Storage;

public readonly record struct StorageItemId
{
    private StorageItemId(string value) => Value = value;

    public string Value { get; }

    /// <summary>
    /// 非本地 URI 的身份：取绝对 URI 串，适用于 <c>content:</c>、<c>https:</c> 等协议源。
    /// 本地 <c>file:</c> URI 的身份需要文件系统规范化，由
    /// <c>PhotoViewer.Core.Storage.IO.LocalStorageIdentity.FromUri</c> 构造。
    /// </summary>
    /// <param name="uri">存储项地址。</param>
    /// <returns>存储身份。</returns>
    /// <exception cref="ArgumentException"><paramref name="uri"/> 是本地 <c>file:</c> URI。</exception>
    public static StorageItemId FromUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.IsFile)
            throw new ArgumentException(
                "本地 file URI 身份由 PhotoViewer.Core.Storage.IO.LocalStorageIdentity.FromUri 构造。",
                nameof(uri));
        return new StorageItemId(uri.AbsoluteUri);
    }

    public static StorageItemId FromProvider(string provider, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return new StorageItemId(provider + ":" + id);
    }

    public override string ToString() => Value;
}
