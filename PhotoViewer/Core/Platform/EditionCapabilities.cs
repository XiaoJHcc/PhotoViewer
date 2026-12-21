namespace PhotoViewer.Core.Platform;

/// <summary>编译期确定的产品版别能力只读口径（ARCH-05）。</summary>
public static class EditionCapabilities
{
#if PHOTOVIEWER_DINO
    public const bool IsAiEdition = true;
#else
    public const bool IsAiEdition = false;
#endif

    /// <summary>当前版别是否包含 DINO 特征提取与相似聚类能力。</summary>
    public const bool HasDino = IsAiEdition;
}
