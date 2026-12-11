namespace PhotoViewer.Core.Database;

/// <summary>特征写入来源；用于订阅方区分批量入库与单图回写，避免单图回写自触发重路由。</summary>
public enum FeatureWriteSource
{
    /// <summary>不发布通知（普通写入或内部修补）。</summary>
    None = 0,

    /// <summary>文件夹批量索引写入。</summary>
    BatchIndex = 1,

    /// <summary>分析栏单图 CV 回写。</summary>
    SingleCv = 2,
}

/// <summary>特征库写入成功通知；<see cref="Fingerprint"/> 为受影响照片指纹。</summary>
public readonly record struct PhotoFeatureWriteNotice(string Fingerprint, FeatureWriteSource Source);
