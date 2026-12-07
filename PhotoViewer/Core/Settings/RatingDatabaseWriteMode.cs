namespace PhotoViewer.Core.Settings;

/// <summary>
/// 星级数据库开启时的写入方式（SETTINGS-09）：可写文件源先完成文件写回再同步数据库，
/// 或只写数据库、不改磁盘原文件。
/// </summary>
public enum RatingDatabaseWriteMode
{
    /// <summary>同时写入文件与数据库；只读源或无 XMP 包不可写格式直接落入数据库。</summary>
    FileAndDatabase = 0,

    /// <summary>仅写入星级数据库，不修改磁盘原文件。</summary>
    DatabaseOnly = 1,
}
