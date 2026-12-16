namespace PhotoViewer.Shared;

/// <summary>控制栏业务分组类型；各组几何分别由 <see cref="ExifBlockGeometry"/>、<see cref="RatingControlGeometry"/> 与 <see cref="ToolbarFlowLayout"/> 给出。</summary>
public enum ControlBarGroupKind
{
    /// <summary>EXIF 摘要块分组。</summary>
    Exif = 0,
    /// <summary>评分分组（纵向布局中反序）。</summary>
    Rating = 1,
    /// <summary>命令按钮分组。</summary>
    Command = 2,
}
