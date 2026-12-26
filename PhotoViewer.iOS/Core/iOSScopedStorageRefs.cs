using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System.Runtime.CompilerServices;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.iOS.Core;

/// <summary>
/// 携带系统授予原 URL 的本地存储引用。
/// 引用本身只保留 URL 实例（授权仍需按次 Start/Stop），不长期持有系统作用域；
/// 打开会话的 <see cref="iOSStorageAccessSession"/> 优先用这里的 URL 建立租约，
/// 避免按路径重建 URL 后系统作用域启动失败。
/// </summary>
internal interface IIOSScopedStorageItem : IStorageItemRef
{
    /// <summary>系统交回的原 URL，顺序即授予顺序；Start/Stop 必须用这些实例。</summary>
    IReadOnlyList<NSUrl> SecurityScopedUrls { get; }
}

/// <summary>系统 URL 在作用域内解析出的本地目标。</summary>
/// <param name="LocalPath">规范化的绝对路径。</param>
/// <param name="IsDirectory">目标是目录。</param>
/// <param name="SecurityScoped">解析时系统授予了安全作用域（引用需保留原 URL）。</param>
/// <param name="StorageId">作用域内按文件系统实际拼写固化的身份。</param>
/// <param name="Profile">作用域内探测的卷画像；离开作用域后路径上的卷属性可能不可读。</param>
internal readonly record struct iOSSystemUrlTarget(
    string LocalPath,
    bool IsDirectory,
    bool SecurityScoped,
    StorageItemId StorageId,
    StorageProfile Profile);

/// <summary>系统 URL → 本地存储引用：外部目标保留原 URL，沙盒目标继续走共享 Local 引用。</summary>
internal static class iOSStorageRefs
{
    /// <summary>按选择器结果建立目录引用（沙盒内的目录仍返回共享 <see cref="LocalFolderRef"/>）。</summary>
    internal static IFolderRef? CreateFolderRef(NSUrl? url, ISecurityScopeAccess? scope = null)
        => ResolvePicked(url, true, scope) as IFolderRef;

    /// <summary>按选择器结果建立文件引用（沙盒内的文件仍返回共享 <see cref="LocalFileRef"/>）。</summary>
    internal static IFileRef? CreateFileRef(NSUrl? url, ISecurityScopeAccess? scope = null)
        => ResolvePicked(url, false, scope) as IFileRef;

    private static IStorageItemRef? ResolvePicked(NSUrl? url, bool directory, ISecurityScopeAccess? scope)
    {
        if (url == null || !TryResolve(url, scope ?? PlatformSecurityScopeAccess.Instance, out var target) ||
            target.IsDirectory != directory)
        {
            return null;
        }

        return Create(url, target, scope);
    }

    /// <summary>按作用域内的解析结果建立引用（<see cref="iOSExternalOpenBridge"/> 使用）。</summary>
    internal static IStorageItemRef Create(NSUrl url, iOSSystemUrlTarget target, ISecurityScopeAccess? scope = null)
    {
        if (!target.SecurityScoped)
        {
            return target.IsDirectory
                ? new LocalFolderRef(target.LocalPath, target.StorageId)
                : new LocalFileRef(target.LocalPath, target.StorageId);
        }

        return target.IsDirectory
            ? new iOSScopedFolderRef(target.LocalPath, [url], scope, target.StorageId, target.Profile)
            : new iOSScopedFileRef(target.LocalPath, [url], scope, target.StorageId, profile: target.Profile);
    }

    /// <summary>在一次有效作用域内探测目标并缓存实际拼写身份，随后立即归还作用域。</summary>
    internal static bool TryResolve(NSUrl url, ISecurityScopeAccess scope, out iOSSystemUrlTarget target)
    {
        iOSSystemUrlTarget resolved = default;
        bool accessible = iOSSecurityScope.TryProbe(scope, url, () =>
        {
            string? candidate = url.Path;
            if (!url.IsFileUrl || string.IsNullOrWhiteSpace(candidate)) return false;

            string path;
            try
            {
                path = Path.GetFullPath(candidate);
            }
            catch (Exception ex)
            {
                AppLog.For(typeof(iOSStorageRefs)).LogWarning(ex, "忽略无效打开路径 (hr={HResult})", ex.HResult);
                return false;
            }

            bool isDirectory = Directory.Exists(path);
            if (!isDirectory && !File.Exists(path)) return false;
            string identityPath = LocalStorageIdentity.ResolvePathForIdentity(path);
            resolved = new iOSSystemUrlTarget(
                path,
                isDirectory,
                false,
                LocalStorageIdentity.FromResolvedLocalPath(identityPath),
                AppleStorageProfileProbe.Detect(url, path));
            return true;
        }, out bool started);

        target = accessible ? resolved with { SecurityScoped = started } : default;
        return accessible;
    }
}

/// <summary>
/// 外部文件引用：委托共享 <see cref="LocalFileRef"/>，并保留系统交回的原 URL。
/// 沙盒目录里的文件不需要本类型。
/// </summary>
internal sealed class iOSScopedFileRef : IFileRef, IIOSScopedStorageItem
{
    private readonly LocalFileRef _inner;
    private readonly ISecurityScopeAccess _scope;
    private readonly iOSScopedFolderRef? _parent;
    private readonly StorageProfile _profile;

    /// <summary>创建文件引用。</summary>
    /// <param name="localPath">规范化绝对路径。</param>
    /// <param name="scopedUrls">系统授予的原 URL（至少一个）。</param>
    /// <param name="scope">系统作用域调用面；产品路径留空即用平台实现。</param>
    /// <param name="storageId">在作用域内取得的文件身份。</param>
    /// <param name="parent">目录直接返回的子文件保留已知父目录。</param>
    /// <param name="profile">作用域内探测的卷画像；子项继承父目录画像。</param>
    /// <param name="enumeratedProperties">目录枚举同时取得的属性快照。</param>
    internal iOSScopedFileRef(
        string localPath,
        IReadOnlyList<NSUrl> scopedUrls,
        ISecurityScopeAccess? scope = null,
        StorageItemId? storageId = null,
        iOSScopedFolderRef? parent = null,
        StorageProfile? profile = null,
        StorageItemBasicProperties? enumeratedProperties = null)
    {
        _inner = storageId is { } id
            ? new LocalFileRef(localPath, id, profile ?? LocalStorageProfile.Detect(localPath), enumeratedProperties)
            : new LocalFileRef(localPath);
        SecurityScopedUrls = [.. scopedUrls];
        _scope = scope ?? PlatformSecurityScopeAccess.Instance;
        _parent = parent;
        _profile = profile ?? _inner.Profile;
    }

    /// <summary>系统交回的原 URL。</summary>
    public IReadOnlyList<NSUrl> SecurityScopedUrls { get; }

    /// <summary>文件名。</summary>
    public string Name => _inner.Name;

    /// <summary>存储地址（本地绝对路径的 URI）。</summary>
    public Uri Path => _inner.Path;

    /// <summary>存储身份。</summary>
    public StorageItemId StorageId => _inner.StorageId;

    /// <summary>存储画像；建立引用时固定，同作用域子项继承。</summary>
    public StorageProfile Profile => _profile;

    /// <summary>本地能力集。</summary>
    public StorageCapabilities Capabilities => _inner.Capabilities;

    /// <summary>本地绝对路径。</summary>
    /// <returns>绝对路径。</returns>
    public string? TryGetLocalPath() => _inner.TryGetLocalPath();

    public StorageItemBasicProperties? TryGetEnumeratedBasicProperties()
        => _inner.TryGetEnumeratedBasicProperties();

    /// <summary>读取文件（调用方须在打开会话租约内调用）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>文件流。</returns>
    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        => _inner.OpenReadAsync(cancellationToken);

    /// <summary>读取基本属性。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>基本属性。</returns>
    public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
        => _inner.GetBasicPropertiesAsync(cancellationToken);

    /// <summary>
    /// 目录子项直接返回已知父目录，由后续存储操作报告访问错误；独立选取的单文件按作用域试探父目录。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已知或可枚举的父目录引用；独立选取的文件没有可访问父目录时为 null。</returns>
    public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_parent != null) return Task.FromResult<IFolderRef?>(_parent);
        if (_inner.TryGetLocalPath() is not { } localPath ||
            System.IO.Path.GetDirectoryName(localPath) is not { } parent)
        {
            return Task.FromResult<IFolderRef?>(null);
        }

        return Task.FromResult<IFolderRef?>(CanEnumerate(parent, out var storageId, out var profile)
            ? new iOSScopedFolderRef(parent, SecurityScopedUrls, _scope, storageId, profile)
            : null);
    }

    /// <summary>随机访问（本地文件直接支持）。</summary>
    /// <param name="mode">访问模式。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>随机访问会话。</returns>
    public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
        StorageAccessMode mode,
        CancellationToken cancellationToken = default)
        => _inner.OpenRandomAccessAsync(mode, cancellationToken);

    /// <summary>原子替换写回（评分等）。</summary>
    /// <param name="writeAsync">写入委托。</param>
    /// <param name="expectedRevision">期望版本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>写入完成的任务。</returns>
    public Task AtomicWriteAsync(
        Func<Stream, CancellationToken, Task> writeAsync,
        StorageRevision? expectedRevision = null,
        CancellationToken cancellationToken = default)
        => _inner.AtomicWriteAsync(writeAsync, expectedRevision, cancellationToken);

    /// <summary>删除文件。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>删除完成的任务。</returns>
    public Task DeleteAsync(CancellationToken cancellationToken = default) => _inner.DeleteAsync(cancellationToken);

    /// <summary>在系统授予的作用域内试枚举父目录：作用域不覆盖父目录时返回 false。</summary>
    /// <param name="directory">父目录绝对路径。</param>
    /// <returns>可枚举时返回 true。</returns>
    private bool CanEnumerate(string directory, out StorageItemId storageId, out StorageProfile profile)
    {
        storageId = default;
        profile = StorageProfile.LocalFast;
        foreach (var url in SecurityScopedUrls)
        {
            StorageItemId resolved = default;
            StorageProfile resolvedProfile = StorageProfile.LocalFast;
            bool accessible = iOSSecurityScope.TryProbe(_scope, url, () =>
            {
                using var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
                entries.MoveNext();
                resolved = LocalStorageIdentity.FromResolvedLocalPath(
                    LocalStorageIdentity.ResolvePathForIdentity(directory));
                resolvedProfile = AppleStorageProfileProbe.Detect(url, directory);
                return true;
            }, out _);
            if (accessible)
            {
                storageId = resolved;
                profile = resolvedProfile;
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 外部目录引用：委托共享 <see cref="LocalFolderRef"/>，并保留系统交回的原 URL
/// （由外部单文件派生的父目录沿用该文件的 URL，租约仍持有已授予的那一份访问权限）。
/// 枚举、查找与新建得到的子项沿用同一批原 URL：系统作用域对目录子树整体有效，
/// 子项按同一实例成对 Start/Stop 即可，不另建书签或逐项导航。
/// </summary>
internal sealed class iOSScopedFolderRef : IFolderRef, IIOSScopedStorageItem
{
    private readonly LocalFolderRef _inner;
    private readonly ISecurityScopeAccess _scope;
    private readonly StorageProfile _profile;

    /// <summary>创建目录引用。</summary>
    /// <param name="localPath">规范化绝对路径。</param>
    /// <param name="scopedUrls">系统授予的原 URL（至少一个）。</param>
    /// <param name="scope">系统作用域调用面；产品路径留空即用平台实现。</param>
    /// <param name="storageId">在作用域内取得的目录身份。</param>
    /// <param name="profile">作用域内探测的卷画像；子项继承父目录画像。</param>
    internal iOSScopedFolderRef(
        string localPath,
        IReadOnlyList<NSUrl> scopedUrls,
        ISecurityScopeAccess? scope = null,
        StorageItemId? storageId = null,
        StorageProfile? profile = null)
    {
        _inner = storageId is { } id
            ? new LocalFolderRef(localPath, id, profile ?? LocalStorageProfile.Detect(localPath))
            : profile is { } explicitProfile
                ? new LocalFolderRef(localPath, LocalStorageIdentity.FromLocalPath(localPath), explicitProfile)
                : new LocalFolderRef(localPath);
        SecurityScopedUrls = [.. scopedUrls];
        _scope = scope ?? PlatformSecurityScopeAccess.Instance;
        _profile = profile ?? _inner.Profile;
    }

    /// <summary>系统交回的原 URL。</summary>
    public IReadOnlyList<NSUrl> SecurityScopedUrls { get; }

    /// <summary>目录名。</summary>
    public string Name => _inner.Name;

    /// <summary>存储地址（带尾分隔符的本地目录 URI）。</summary>
    public Uri Path => _inner.Path;

    /// <summary>存储身份。</summary>
    public StorageItemId StorageId => _inner.StorageId;

    /// <summary>存储画像；建立引用时固定，同作用域子项继承。</summary>
    public StorageProfile Profile => _profile;

    /// <summary>本地能力集。</summary>
    public StorageCapabilities Capabilities => _inner.Capabilities;

    /// <summary>本地绝对路径。</summary>
    /// <returns>绝对路径。</returns>
    public string? TryGetLocalPath() => _inner.TryGetLocalPath();

    /// <summary>枚举目录内容（调用方须在打开会话租约内调用），子项沿用同一批原 URL。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>子项流。</returns>
    public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var item in _inner.GetItemsAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return ScopeChild(item);
        }
    }

    /// <summary>按名称查找子文件，子项沿用同一批原 URL。</summary>
    /// <param name="name">文件名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>子文件引用；不存在时为 null。</returns>
    public async Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
    {
        var file = await _inner.FindFileAsync(name, cancellationToken).ConfigureAwait(false);
        return file is null ? null : (IFileRef)ScopeChild(file);
    }

    /// <summary>
    /// 新建空子文件（调用方随后写入，例如结构写回），子项沿用同一批原 URL。
    /// 评分写回不会为缺少 sidecar 的照片新建文件。
    /// </summary>
    /// <param name="name">文件名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>子文件引用。</returns>
    public async Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default)
    {
        var file = await _inner.CreateFileAsync(name, cancellationToken).ConfigureAwait(false);
        return (IFileRef)ScopeChild(file);
    }

    /// <summary>
    /// 原子新建子文件并写入内容：直接转发共享本地目录实现的同目录临时文件 + 原子改名落位，
    /// 目标已存在时绝不覆盖；子项沿用同一批原 URL。
    /// </summary>
    public async Task<IFileRef> CreateFileWithContentAsync(
        string name,
        Func<Stream, CancellationToken, Task> writeAsync,
        CancellationToken cancellationToken = default)
    {
        var file = await _inner.CreateFileWithContentAsync(name, writeAsync, cancellationToken).ConfigureAwait(false);
        return (IFileRef)ScopeChild(file);
    }

    /// <summary>把子项包成携带同一批原 URL 的外部引用；非本地项原样返回。</summary>
    /// <param name="item">目录枚举或查找得到的子项。</param>
    /// <returns>带系统作用域的子项引用。</returns>
    private IStorageItemRef ScopeChild(IStorageItemRef item)
    {
        if (item.TryGetLocalPath() is not { } path)
        {
            return item;
        }

        return item switch
        {
            LocalFolderRef => new iOSScopedFolderRef(path, SecurityScopedUrls, _scope, item.StorageId, Profile),
            LocalFileRef => new iOSScopedFileRef(path, SecurityScopedUrls, _scope, item.StorageId,
                parent: this, profile: Profile,
                enumeratedProperties: (item as LocalFileRef)?.TryGetEnumeratedBasicProperties()),
            _ => item,
        };
    }
}
