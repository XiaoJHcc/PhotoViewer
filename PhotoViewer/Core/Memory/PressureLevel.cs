namespace PhotoViewer.Core.Memory;

/// <summary>
/// 内存压力级别。进入阈值语义见 <see cref="MemoryGovernor"/>；各级响应矩阵以架构文档 §5.5 为唯一信源。
/// </summary>
public enum PressureLevel
{
    /// <summary>正常。</summary>
    Normal,

    /// <summary>注意:可用内存低于预算 20%。缩略图收窄、主缓存清理未入排名项、预取窗口收窄到 ±3 核心窗口。</summary>
    Caution,

    /// <summary>警告:低于 12% 或收到 OS 告警。主缓存收窄到核心对比窗口、分析/增强清空、ONNX 卸载、预取暂停、解码并发降 1。</summary>
    Warning,

    /// <summary>危急:低于 6% 或连续告警。只保留当前纹理,一切后台工作取消。</summary>
    Critical,
}
