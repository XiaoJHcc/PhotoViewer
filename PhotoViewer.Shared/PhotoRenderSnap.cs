namespace PhotoViewer.Shared;

/// <summary>
/// 照片绘制矩形的纯几何：适应态静止且代理显示尺寸与目标绘制尺寸相差不超过 2 物理像素时，
/// 把绘制矩形吸附到物理整像素，消除亚像素双线性软化；其他情况保持浮点连续变换。
/// 只处理像素与方向码，纹理上传与坐标换算由各壳负责。
/// </summary>
public static class PhotoRenderSnap
{
    /// <summary>允许吸附的尺寸误差（物理像素）。</summary>
    private const double SnapTolerancePixels = 2.0;

    /// <summary>边缘容差：纹理比目标略大一点点时不吸附，避免越界。</summary>
    private const double BoundaryTolerancePixels = 0.5;

    /// <summary>
    /// 计算适应态的绘制矩形（物理像素）：默认按中心与绘制尺寸给出浮点矩形；
    /// 满足吸附条件时改为纹理显示朝向的整像素尺寸并夹取到目标区域内。
    /// </summary>
    /// <param name="targetWidthPx">目标区域宽（物理像素）。</param>
    /// <param name="targetHeightPx">目标区域高（物理像素）。</param>
    /// <param name="drawWidthPx">当前浮点绘制宽。</param>
    /// <param name="drawHeightPx">当前浮点绘制高。</param>
    /// <param name="centerXPx">绘制中心 X。</param>
    /// <param name="centerYPx">绘制中心 Y。</param>
    /// <param name="isFit">是否处于适应态。</param>
    /// <param name="textureWidthPx">GPU 纹理宽（未应用方向）。</param>
    /// <param name="textureHeightPx">GPU 纹理高（未应用方向）。</param>
    /// <param name="orientation">EXIF 方向码。</param>
    /// <returns>绘制矩形与是否发生吸附。</returns>
    public static (double Left, double Top, double Width, double Height, bool Snapped) ComputeDrawRectPixels(
        double targetWidthPx, double targetHeightPx,
        double drawWidthPx, double drawHeightPx,
        double centerXPx, double centerYPx,
        bool isFit,
        int textureWidthPx, int textureHeightPx, int orientation)
    {
        double left = centerXPx - drawWidthPx * 0.5;
        double top = centerYPx - drawHeightPx * 0.5;

        if (!isFit
            || textureWidthPx <= 0 || textureHeightPx <= 0
            || targetWidthPx <= 0 || targetHeightPx <= 0)
        {
            return (left, top, drawWidthPx, drawHeightPx, false);
        }

        int texDispW = orientation >= 5 ? textureHeightPx : textureWidthPx;
        int texDispH = orientation >= 5 ? textureWidthPx : textureHeightPx;

        if (Math.Abs(texDispW - drawWidthPx) <= SnapTolerancePixels
            && Math.Abs(texDispH - drawHeightPx) <= SnapTolerancePixels
            && texDispW <= targetWidthPx + BoundaryTolerancePixels
            && texDispH <= targetHeightPx + BoundaryTolerancePixels)
        {
            double snappedW = texDispW;
            double snappedH = texDispH;
            double snappedLeft = Math.Clamp(
                Math.Round(centerXPx - snappedW * 0.5), 0, Math.Max(0, targetWidthPx - snappedW));
            double snappedTop = Math.Clamp(
                Math.Round(centerYPx - snappedH * 0.5), 0, Math.Max(0, targetHeightPx - snappedH));
            return (snappedLeft, snappedTop, snappedW, snappedH, true);
        }

        return (left, top, drawWidthPx, drawHeightPx, false);
    }
}
