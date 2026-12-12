using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System.Globalization;
using System.Text;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.Settings;

/// <summary>本地文件实现，写入走 <see cref="LocalFileRef.AtomicWriteAsync"/>（唯一临时名 + 原子替换）。</summary>
public sealed class FileSettingsStore : ISettingsStore
{
    private static readonly ILogger Log = AppLog.For<FileSettingsStore>();

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly LocalFileRef _file;

    public FileSettingsStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FilePath = System.IO.Path.GetFullPath(path);
        _file = new LocalFileRef(FilePath);
    }

    public string FilePath { get; }

    /// <summary>
    /// 本载体是否正指向当前进程只读的数据根设置文档；仓库据此在初始化时直接进入不可写状态。
    /// </summary>
    internal bool TargetsReadOnlyDefaultRoot
        => AppDataRoot.IsInitialized && AppDataRoot.IsReadOnly && TargetsDefaultRoot;

    /// <summary>按规范化绝对路径判断是否落在数据根设置文档；Windows 忽略大小写，其余平台按序数比较。</summary>
    private bool TargetsDefaultRoot
        => string.Equals(
            Path.GetFullPath(FilePath),
            Path.GetFullPath(AppDataRoot.SettingsFilePath),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public async Task<SettingsStoreLoadResult> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var content = await File.ReadAllTextAsync(FilePath, Utf8NoBom, cancellationToken)
                .ConfigureAwait(false);
            return SettingsStoreLoadResult.FromContent(content);
        }
        catch (FileNotFoundException)
        {
            return SettingsStoreLoadResult.Absent;
        }
        catch (DirectoryNotFoundException)
        {
            return SettingsStoreLoadResult.Absent;
        }
    }

    public async Task SaveAsync(string json, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(json);
        EnsureDefaultRootWritable();

        var directory = System.IO.Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var bytes = Utf8NoBom.GetBytes(json);
        await _file.AtomicWriteAsync(
            async (stream, token) =>
            {
                await stream.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false);
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task<string?> BackupCorruptAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureDefaultRootWritable();
        if (!File.Exists(FilePath))
            throw new IOException($"没有可备份的设置文件：{FilePath}");

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var backupPath = $"{FilePath}.corrupt-{stamp}-{Guid.NewGuid():N}";
        File.Copy(FilePath, backupPath, overwrite: false);
        TrimCorruptBackups(backupPath);
        return Task.FromResult<string?>(backupPath);
    }

    /// <summary>设置文档经规范化后正好落在进程数据根时，写入前执行数据根只读守卫。</summary>
    private void EnsureDefaultRootWritable()
    {
        if (!AppDataRoot.IsInitialized) return;
        if (TargetsDefaultRoot)
            AppDataRoot.EnsureWritable();
    }

    private void TrimCorruptBackups(string newBackupPath)
    {
        var directory = System.IO.Path.GetDirectoryName(FilePath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
        var prefix = System.IO.Path.GetFileName(FilePath) + ".corrupt-";
        var stale = Directory.GetFiles(directory, prefix + "*")
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.CreationTimeUtc)
            .ThenByDescending(info => info.Name, StringComparer.Ordinal)
            .Where(info => !string.Equals(info.FullName, newBackupPath, StringComparison.Ordinal))
            .Skip(2);
        foreach (var info in stale)
        {
            try { info.Delete(); }
            catch (Exception exception)
            {
                Log.LogWarning(exception, "清理旧设置备份失败（{InfoFullName}）：", info.FullName);
            }
        }
    }
}
