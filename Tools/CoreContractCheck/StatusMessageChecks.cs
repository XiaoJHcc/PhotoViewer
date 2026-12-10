using System.Xml;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace CoreContractCheck;

internal static class StatusMessageChecks
{
    public static void Run(Checks c)
    {
        c.Section("浮窗错误文案归因");
        c.Equal("打开失败映射权限原因", "无法打开：a.jpg（没有访问权限）",
            StatusMessages.OpenFailed("a.jpg", StatusMessages.ReasonFor(new UnauthorizedAccessException("Access denied"))));
        c.Equal("文件夹失败映射丢失目标", "无法读取文件夹：照片（文件或文件夹不存在，或路径不可用）",
            StatusMessages.FolderOpenFailed("照片", StatusMessages.ReasonFor(new DirectoryNotFoundException("Could not find directory"))));
        c.Equal("授权失效自动拆出原因与重选建议", "无法读取文件夹：照片（访问授权已失效），请重新选择",
            StatusMessages.FolderOpenFailed("照片", new StorageException(StorageError.AccessRevoked, Strings.Reason.AccessRevoked)));
        c.Equal("保留显式用户存储原因并去重文件名前缀", "无法打开：a.jpg（为只读文件）",
            StatusMessages.OpenFailed("a.jpg", StatusMessages.ReasonFor(new StorageException(StorageError.AccessDenied, "a.jpg 为只读文件"))));
        c.Equal("包装底层异常时不透传内部操作拼装串", "没有访问或写入权限",
            StatusMessages.ReasonFor(StorageException.From(new UnauthorizedAccessException("denied"), "解析 a.jpg 的 JPEG XMP")));
        c.Equal("去重中文冒号文件名前缀", "无法写入星级：a.jpg（缺少XMP元数据，暂不支持新建）",
            StatusMessages.RatingWriteFailed("a.jpg", "a.jpg：缺少XMP元数据，暂不支持新建"));
        c.Equal("Full 失败包含对象与解码原因", "无法载入全分辨率：a.jpg（文件内容无效或已损坏）",
            StatusMessages.FullLoadFailed("a.jpg", StatusMessages.ReasonFor(new InvalidDataException("invalid image"))));
        c.Equal("分享失败包含对象与原因", "无法分享：a.jpg（无法写入临时缓存）",
            StatusMessages.ShareFailed("a.jpg", Strings.Reason.ShareTempCacheFailed));
        c.Equal("主图失败详情不重复动作前缀", "a.jpg（文件内容无效或已损坏）",
            StatusMessages.DecodeFailedDetail("a.jpg", StatusMessages.ReasonFor(new InvalidDataException("invalid image"))));
        c.Equal("主图失败详情支持三段式建议补充", "a.jpg（加载已中断），请重新选择",
            StatusMessages.DecodeFailedDetail("a.jpg", Strings.Reason.LoadInterrupted, Strings.Advice.Reselect));
        c.Equal("XMP 错误不泄露解析器原文", "XMP元数据格式损坏或无法解析",
            StatusMessages.ReasonFor(new XmlException("Unexpected token at line 1")));
        c.Equal("未知异常不暴露类型和内部消息且不使用机翻腔", "未知错误",
            StatusMessages.ReasonFor(new InvalidOperationException("CLR internal failure")));
        c.Equal("保留解码器明确给出的用户原因", "系统不支持该RAW文件的格式或相机机型",
            StatusMessages.ReasonFor(new UserFacingException(Strings.Reason.RawUnsupported)));
        c.Equal("无原因时保持对象与动作", "无法写入星级：a.jpg",
            StatusMessages.RatingWriteFailed("a.jpg"));
        c.Equal("部分写入保留独立动作", "星级写入不完整：a.jpg",
            StatusMessages.RatingWriteFailed("a.jpg", partial: true));
        c.Equal("部分写入带原因时自动附加现状补充", "星级写入不完整：a.jpg（目标为只读，无法写入），部分来源星级可能不一致",
            StatusMessages.RatingWriteFailed("a.jpg", Strings.Reason.ReadOnly, partial: true));
        c.Equal("外部修改拆出原因与重试建议", "无法写入星级：a.jpg（在操作期间被其他程序修改），请重试",
            StatusMessages.RatingWriteFailed("a.jpg",
                StatusMessages.ReasonAndAdviceFor(StorageException.ChangedExternally("a.jpg")).Reason,
                advice: StatusMessages.ReasonAndAdviceFor(StorageException.ChangedExternally("a.jpg")).Advice));
        c.Equal("数据库同步失败不产生多层冒号并明确原文件已保存", "无法同步星级数据库：a.jpg（没有访问权限），原文件已保存",
            StatusMessages.RatingDatabaseSyncFailed("a.jpg", Strings.Reason.AccessDenied));
    }
}
