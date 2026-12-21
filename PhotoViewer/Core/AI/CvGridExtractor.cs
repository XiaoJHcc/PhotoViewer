using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.AI;

/// <summary>
/// CV 网格 v4 提取器（中心采样 + Marziliano 边宽量化 + 结构张量方向）。
/// 锐度路径沿用 v3：每格中心取 P=clamp(短边/32, 64, 192) 的块测最锐 20% 边宽。
/// 抖动路径升级为：
///   - 用结构张量 (Sxx,Syy,Sxy) 在块上累出主梯度方向 θ_st 与各向异性 A=(λ1-λ2)/(λ1+λ2)
///   - drag_bucket = 离 θ_st 最近的 8 方向 bucket（不再选 max-width bucket，避免被孤立长边拐走）
///   - drag_width = drag_bucket 的中位绝对边宽（px）
///   - drag_direction = θ_st + π/2，限到 [0,π)
///   - 各向异性 A 写到标量 5，下游用作"无主方向"掩膜
///   - MaxHalfWidth 按对角线 0.8% 自适应，让超长建筑边能诚实显示为"肌理色"
///   - MinEdgesPerBucket 5→3，让稀疏拖影方向（小光斑旋转抖）能进入中位数统计
/// 采样命中纯色块时仍以 NaN 标记，由热力图渲染层处理。
/// </summary>
public static class CvGridExtractor
{
    private const int Grid = CvGridResult.GridSize;
    private const int BucketCount = 8;
    private const int BinCount = 64;
    /// <summary>r3：luma 直方图 bin 数（0-255 标度，每 bin 4 灰阶）。p2/p98 用此精度。</summary>
    private const int LumaBinCount = 64;
    private const int MinEdgesForRead = 80;
    private const int MinEdgesPerBucket = 3;
    private const float PlateauRatio = 0.25f;
    private const float P20Fraction = 0.2f;
    /// <summary>边强度绝对下限（luma 0-255 标度的 Sobel 幅值）；块内 p90 不及此则整块判 NaN。</summary>
    private const float TauEdgeFloor = 30f;
    /// <summary>单边步进上限相对对角线的比例（v4：对角线 7211 → 58 px，让"肌理色"段不被截断）。</summary>
    private const float MaxHalfWidthRatio = 0.008f;
    /// <summary>单边步进的硬下限，避免极小图算到 0。</summary>
    private const int MaxHalfWidthMin = 8;

    /// <summary>对外入口:异步包一层,实际计算在 <see cref="Extract"/> 里。</summary>
    public static Task<CvGridResult> ExtractAsync(DecodedImage image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        return Task.Run(() => Extract(image, cancellationToken), cancellationToken);
    }

    /// <summary>调试入口:直接喂 8-bit luma 平面(行优先),跳过文件解码路径。CvDebugTool 等命令行工具用。</summary>
    public static CvGridResult ExtractFromLuma(float[] luma, int w, int h, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(luma);
        if (luma.Length != w * h) throw new ArgumentException("luma length mismatch", nameof(luma));
        return ExtractCore(luma, null, w, h, cancellationToken);
    }

    private static CvGridResult Extract(DecodedImage image, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ExtractCore(null, image, image.Width, image.Height, ct);
    }

    private static CvGridResult ExtractCore(float[]? fullLuma, DecodedImage? image, int w, int h, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data = new float[CvGridResult.DataLength];
        // 先把所有 NaN 填满;命中的格再覆盖回去,未命中/不足的自动留 NaN。
        for (int i = 0; i < data.Length; i++) data[i] = float.NaN;

        // 根据短边自适应块尺寸:短边/Grid 是格心间距,用它作为块边长可以几乎不重叠。
        int shortSide = Math.Min(w, h);
        int blockSize = Math.Clamp(shortSide / Grid, CvGridResult.MinBlockSize, CvGridResult.MaxBlockSize);
        if (shortSide < CvGridResult.MinBlockSize)
        {
            return new CvGridResult { Version = CvGridResult.CurrentVersion, Data = data };
        }

        // v4:单边步进上限按对角线 0.8% 自适应,让单边最大 ~58 px @ 6000×4000,
        // 总宽天花板 1.6% D 高于"肌理色"段下限 1.25% D,确保超长建筑边能完整测出。
        float diagonal = MathF.Sqrt((float)w * w + (float)h * h);
        int maxHalfWidth = Math.Max(MaxHalfWidthMin, (int)MathF.Round(diagonal * MaxHalfWidthRatio));

        var options = AnalysisParallelOptions(ct, out var linked);
        var activeCt = options.CancellationToken;
        try
        {
            Parallel.For(0, Grid * Grid, options,
                () => new CellScratch(),
                (idx, _, scratch) =>
                {
                    activeCt.ThrowIfCancellationRequested();
                    int gy = idx / Grid;
                    int gx = idx % Grid;
                    // 格中心像素坐标(连续坐标取整)
                    int cx = (int)((gx + 0.5) * w / Grid);
                    int cy = (int)((gy + 0.5) * h / Grid);
                    int half = blockSize / 2;
                    int bx0 = cx - half;
                    int by0 = cy - half;
                    int bx1 = cx + half;
                    int by1 = cy + half;
                    // 越界时平移;平移后仍超短边就收缩。
                    if (bx0 < 0) { bx1 -= bx0; bx0 = 0; }
                    if (by0 < 0) { by1 -= by0; by0 = 0; }
                    if (bx1 > w) { bx0 -= (bx1 - w); bx1 = w; }
                    if (by1 > h) { by0 -= (by1 - h); by1 = h; }
                    bx0 = Math.Max(0, bx0);
                    by0 = Math.Max(0, by0);
                    int bw = bx1 - bx0;
                    int bh = by1 - by0;
                    if (bw < CvGridResult.MinBlockSize || bh < CvGridResult.MinBlockSize) return scratch;

                    if (image != null)
                    {
                        ComputeCellFromImage(image, w, h, bx0, by0, bw, bh, gy, gx, maxHalfWidth, data, scratch, activeCt);
                    }
                    else
                    {
                        ComputeCell(fullLuma!, w, 0, 0, w, h, bx0, by0, bw, bh, gy, gx, maxHalfWidth, data, scratch);
                    }
                    return scratch;
                },
                static _ => { });
        }
        finally
        {
            linked?.Dispose();
        }

        return new CvGridResult { Version = CvGridResult.CurrentVersion, Data = data };
    }

    /// <summary>
    /// 单格处理:在块内算 Sobel + luma 直方图 → 自适应 τ_edge → NMS → Marziliano 测宽 → 方向桶。
    /// 7 标量直接写入输出数组(含 block_contrast = luma p98-p2)。
    /// </summary>
    private static void ComputeCell(
        float[] luma, int lumaStride, int lumaOriginX, int lumaOriginY,
        int w, int h,
        int bx0, int by0, int bw, int bh,
        int gy, int gx, int maxHalfWidth, float[] data, CellScratch scratch)
    {
        int px = bw * bh;
        var magArr = ArrayPool<float>.Shared.Rent(px);
        var sxArr = ArrayPool<float>.Shared.Rent(px);
        var syArr = ArrayPool<float>.Shared.Rent(px);
        try
        {
            scratch.Clear();

            // 结构张量累加器：覆盖整个块（不限于强边像素），用每像素的 (sx,sy) 加权 mag²。
            // 张量的 (Sxx,Syy,Sxy) 给出"哪个方向能量更集中"，比单条边的方向更稳健。
            double sxx = 0, syy = 0, sxy = 0;
            float magMax = 0f;

            // r3 新增：64 bin luma 直方图（0-255 标度，每 bin 4 灰阶），扫完取 p98-p2 作 block_contrast。
            // 用 stackalloc 避免分配；bin 计数总数 = bw*bh，最大 ~36864 远低于 int 上限。
            Span<int> lumaHist = stackalloc int[LumaBinCount];
            int lumaPxCount = 0;

            // Sobel：块内每像素求 sx/sy/mag；全图外圈 1 像素填 0。
            for (int y = 0; y < bh; y++)
            {
                int absY = by0 + y;
                bool rowEdge = absY <= 0 || absY >= h - 1;
                int row = (absY - lumaOriginY) * lumaStride - lumaOriginX;
                int rowPrev = row - lumaStride;
                int rowNext = row + lumaStride;
                for (int x = 0; x < bw; x++)
                {
                    int absX = bx0 + x;
                    int idx = y * bw + x;

                    // luma 直方图：每像素都算，包括边界（边界 mag 填 0 但亮度仍要参与跨度）。
                    float lv = luma[row + absX];
                    int lb = (int)(lv * LumaBinCount / 256f);
                    if (lb < 0) lb = 0;
                    else if (lb >= LumaBinCount) lb = LumaBinCount - 1;
                    lumaHist[lb]++;
                    lumaPxCount++;

                    if (rowEdge || absX <= 0 || absX >= w - 1)
                    {
                        magArr[idx] = 0f;
                        sxArr[idx] = 0f;
                        syArr[idx] = 0f;
                        continue;
                    }
                    float l = luma[row + absX - 1];
                    float r = luma[row + absX + 1];
                    float u = luma[rowPrev + absX];
                    float d = luma[rowNext + absX];
                    float ul = luma[rowPrev + absX - 1];
                    float ur = luma[rowPrev + absX + 1];
                    float dl = luma[rowNext + absX - 1];
                    float dr = luma[rowNext + absX + 1];
                    float sx = (ur + 2f * r + dr) - (ul + 2f * l + dl);
                    float sy = (dl + 2f * d + dr) - (ul + 2f * u + ur);
                    float mag = MathF.Sqrt(sx * sx + sy * sy);
                    sxArr[idx] = sx;
                    syArr[idx] = sy;
                    magArr[idx] = mag;
                    if (mag > magMax) magMax = mag;

                    sxx += sx * sx;
                    syy += sy * sy;
                    sxy += sx * sy;
                }
            }

            // r3:先算 block_contrast = luma p98 - p2(4 灰阶分辨率,对单像素噪点尖峰鲁棒)。
            // v5 升级:contrast 直接写进 result.Data 第 7 标量,与其他 6 标量同等持久化。
            float contrast = 0f;
            if (lumaPxCount > 0)
            {
                int target2 = (int)MathF.Ceiling(lumaPxCount * 0.02f);
                int target98 = (int)MathF.Ceiling(lumaPxCount * 0.98f);
                int cumL = 0;
                int p2Bin = 0, p98Bin = LumaBinCount - 1;
                bool p2Set = false;
                for (int b = 0; b < LumaBinCount; b++)
                {
                    cumL += lumaHist[b];
                    if (!p2Set && cumL >= target2) { p2Bin = b; p2Set = true; }
                    if (cumL >= target98) { p98Bin = b; break; }
                }
                contrast = (p98Bin - p2Bin) * (256f / LumaBinCount);
            }
            WriteScalar(data, CvGridResult.ContrastScalarIndex, gy, gx, contrast);

            // 结构张量主梯度方向 θ_st 与各向异性 A：
            // λ1,2 = (Sxx+Syy)/2 ± √(((Sxx-Syy)/2)² + Sxy²)
            // 主梯度方向 θ = atan2(2·Sxy, Sxx-Syy) / 2
            double trace = sxx + syy;
            double diff = sxx - syy;
            double offDiag = 2.0 * sxy;
            double radical = Math.Sqrt(diff * diff + offDiag * offDiag);
            double anisotropy = trace > 1e-9 ? radical / trace : 0.0;
            if (anisotropy > 1.0) anisotropy = 1.0;
            double thetaSt = 0.5 * Math.Atan2(offDiag, diff); // ∈ (-π/2, π/2]
            // 折到 [0,π)，让方向与 bucket 同标度。
            double thetaStPos = thetaSt < 0 ? thetaSt + Math.PI : thetaSt;
            if (thetaStPos >= Math.PI) thetaStPos -= Math.PI;

            WriteScalar(data, 5, gy, gx, (float)anisotropy);

            if (magMax < 1e-3f)
            {
                WriteScalar(data, 0, gy, gx, 0f);
                return;
            }

            // 自适应 τ_edge = 块内 mag 的 p90（用 64 bin 直方图估算）。
            Span<int> hist = stackalloc int[BinCount];
            int nonZero = 0;
            for (int i = 0; i < px; i++)
            {
                float m = magArr[i];
                if (m <= 1e-3f) continue;
                int b = (int)(m / magMax * BinCount);
                if (b >= BinCount) b = BinCount - 1;
                hist[b]++;
                nonZero++;
            }
            int target = (int)(nonZero * 0.9);
            int cum = 0;
            int p90Bin = BinCount - 1;
            for (int b = 0; b < BinCount; b++)
            {
                cum += hist[b];
                if (cum >= target) { p90Bin = b; break; }
            }
            float tauEdge = (p90Bin + 0.5f) / BinCount * magMax;
            // 绝对下限兜底：纯色 / 极弱纹理块的 p90 可能远低于真边阈值，强行采样会挤出"假边"。
            if (tauEdge < TauEdgeFloor)
            {
                WriteScalar(data, 0, gy, gx, 0f);
                return;
            }
            float tauPlateau = tauEdge * PlateauRatio;

            var widths = scratch.Widths;
            var buckets = scratch.Buckets;

            for (int y = 1; y < bh - 1; y++)
            {
                int row = y * bw;
                for (int x = 1; x < bw - 1; x++)
                {
                    int idx = row + x;
                    float mag = magArr[idx];
                    if (mag < tauEdge) continue;

                    float sx = sxArr[idx];
                    float sy = syArr[idx];
                    bool horizontal = MathF.Abs(sx) >= MathF.Abs(sy);

                    // NMS：只沿主导轴做局部极大抑制。
                    if (horizontal)
                    {
                        if (magArr[idx - 1] > mag || magArr[idx + 1] > mag) continue;
                    }
                    else
                    {
                        if (magArr[idx - bw] > mag || magArr[idx + bw] > mag) continue;
                    }

                    int dx = horizontal ? (sx >= 0 ? 1 : -1) : 0;
                    int dy = horizontal ? 0 : (sy >= 0 ? 1 : -1);

                    int right = StepUntilPlateau(magArr, bw, bh, x, y, dx, dy, tauPlateau, maxHalfWidth);
                    int left = StepUntilPlateau(magArr, bw, bh, x, y, -dx, -dy, tauPlateau, maxHalfWidth);
                    if (right <= 0 || left <= 0) continue;

                    float width = right + left;
                    widths.Add(width);

                    double theta = Math.Atan2(sy, sx);
                    double norm = (theta + Math.PI) / Math.PI;
                    if (norm >= 1.0) norm -= 1.0;
                    int bin = (int)(norm * BucketCount);
                    if (bin >= BucketCount) bin = BucketCount - 1;
                    buckets[bin].Add(width);
                }
            }

            int edgeCount = widths.Count;
            WriteScalar(data, 0, gy, gx, edgeCount);
            if (edgeCount < MinEdgesForRead) return;

            widths.Sort();
            int p20End = Math.Max(1, (int)(widths.Count * P20Fraction));
            double p20Sum = 0;
            for (int i = 0; i < p20End; i++) p20Sum += widths[i];
            float p20 = (float)(p20Sum / p20End);
            float median = widths[widths.Count / 2];

            // 候选 bucket：边数足够、有可用中位边宽。
            var bucketMedian = scratch.BucketMedian;
            for (int b = 0; b < BucketCount; b++) bucketMedian[b] = float.NaN;
            for (int b = 0; b < BucketCount; b++)
            {
                if (buckets[b].Count < MinEdgesPerBucket) continue;
                buckets[b].Sort();
                bucketMedian[b] = buckets[b][buckets[b].Count / 2];
            }

            // v4-st：drag_bucket = 离 (θ_st + π/2) 最近的有效 bucket（环绕距离）。
            // 关键修正（v4-st-r1）：之前选 θ_st 自身那个 bucket 等价于"读主结构边的横向锐度"——
            // 主结构边永远是 1-3 px 锐的，不论拖影有多长，所以颜色永远落在灰→暗红段。
            // 真正被运动模糊拉成 ramp 的是 **垂直于主结构** 的那批边（它们的 gradient 沿拖影方向）；
            // 它们的 Marziliano 横向宽度 ≈ 拖影长度，正是我们想读的。
            double dragGradDir = thetaStPos + Math.PI / 2;
            if (dragGradDir >= Math.PI) dragGradDir -= Math.PI;
            float bucketStep = MathF.PI / BucketCount; // π/8
            int dragBucket = -1;
            double bestDelta = double.PositiveInfinity;
            for (int b = 0; b < BucketCount; b++)
            {
                if (float.IsNaN(bucketMedian[b])) continue;
                double bucketCenter = (b + 0.5) * bucketStep;
                double delta = Math.Abs(bucketCenter - dragGradDir);
                if (delta > Math.PI / 2) delta = Math.PI - delta; // 环绕
                if (delta < bestDelta)
                {
                    bestDelta = delta;
                    dragBucket = b;
                }
            }

            float dragWidth = dragBucket >= 0 ? bucketMedian[dragBucket] : float.NaN;
            // drag_direction = θ_st + π/2（拖影线方向，无极性 [0,π)）；与 drag_bucket 中心同角度，
            // 但用结构张量值消除 ±π/16 的 bucket 量化抖动。
            float dragDir = float.NaN;
            if (dragBucket >= 0)
            {
                dragDir = (float)dragGradDir;
            }

            WriteScalar(data, 1, gy, gx, p20);
            WriteScalar(data, 2, gy, gx, median);
            WriteScalar(data, 3, gy, gx, dragWidth);
            WriteScalar(data, 4, gy, gx, dragDir);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(magArr);
            ArrayPool<float>.Shared.Return(sxArr);
            ArrayPool<float>.Shared.Return(syArr);
        }
    }

    /// <summary>
    /// 从 (x,y) 出发沿 (dx,dy) 单向步进，直到 mag 跌破 τ_plateau 或超过 maxHalfWidth；
    /// 返回走出的步数。撞到块边界返回 0（整条边丢弃）。
    /// </summary>
    private static int StepUntilPlateau(float[] mag, int bw, int bh, int x, int y, int dx, int dy, float tauPlateau, int maxHalfWidth)
    {
        for (int k = 1; k <= maxHalfWidth; k++)
        {
            int nx = x + k * dx;
            int ny = y + k * dy;
            if (nx < 0 || nx >= bw || ny < 0 || ny >= bh) return 0;
            if (mag[ny * bw + nx] < tauPlateau) return k;
        }
        return maxHalfWidth;
    }

    private static void WriteScalar(float[] data, int scalar, int gy, int gx, float value)
    {
        data[scalar * CvGridResult.PlaneLength + gy * Grid + gx] = value;
    }

    /// <summary>
    /// 仅对当前格所需的局部矩形按 Rec.709 转灰度(Bgra32 字节序:B,G,R,A),再交给 <see cref="ComputeCell"/>。
    /// 矩形包含块本体、Sobel 3×3 邻域与单边步进可达边界,并裁剪到图像范围。
    /// </summary>
    private static void ComputeCellFromImage(
        DecodedImage image, int w, int h,
        int bx0, int by0, int bw, int bh,
        int gy, int gx, int maxHalfWidth, float[] data, CellScratch scratch, CancellationToken ct)
    {
        int pad = maxHalfWidth + 1;
        int rx0 = Math.Max(0, bx0 - pad);
        int ry0 = Math.Max(0, by0 - pad);
        int rx1 = Math.Min(w - 1, bx0 + bw - 1 + pad);
        int ry1 = Math.Min(h - 1, by0 + bh - 1 + pad);
        int rectW = rx1 - rx0 + 1;
        int rectH = ry1 - ry0 + 1;

        int srcStride = image.Stride;
        var src = image.Pixels;
        var luma = ArrayPool<float>.Shared.Rent(rectW * rectH);
        try
        {
            for (int y = ry0; y <= ry1; y++)
            {
                if (((y - ry0) & 31) == 0) ct.ThrowIfCancellationRequested();
                long row = (long)y * srcStride;
                int dst = (y - ry0) * rectW;
                for (int x = rx0; x <= rx1; x++)
                {
                    long i = row + x * 4;
                    byte b = src[i + 0];
                    byte g = src[i + 1];
                    byte r = src[i + 2];
                    luma[dst + (x - rx0)] = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                }
            }
            ComputeCell(luma, rectW, rx0, ry0, w, h, bx0, by0, bw, bh, gy, gx, maxHalfWidth, data, scratch);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(luma);
        }
    }

    /// <summary>单线程工作区：跨格复用边宽与方向桶列表，避免每格反复分配。</summary>
    private sealed class CellScratch
    {
        public readonly List<float> Widths = new(1024);
        public readonly List<float>[] Buckets = CreateBuckets();
        public readonly float[] BucketMedian = new float[BucketCount];

        public void Clear()
        {
            Widths.Clear();
            for (int i = 0; i < Buckets.Length; i++) Buckets[i].Clear();
        }

        private static List<float>[] CreateBuckets()
        {
            var buckets = new List<float>[BucketCount];
            for (int i = 0; i < BucketCount; i++) buckets[i] = new List<float>(64);
            return buckets;
        }
    }

    /// <summary>批量 scope 的调度与取消口径；联动令牌源由本方法创建、由调用方释放。</summary>
    private static ParallelOptions AnalysisParallelOptions(CancellationToken ct, out CancellationTokenSource? linked)
    {
        linked = null;
        if (!BatchAnalysisContext.IsActive) return new ParallelOptions { CancellationToken = ct };

        var scope = BatchAnalysisContext.CancellationToken();
        if (!ct.CanBeCanceled)
        {
            ct = scope;
        }
        else if (scope.CanBeCanceled && scope != ct)
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, scope);
            ct = linked.Token;
        }
        return new ParallelOptions { TaskScheduler = BatchAnalysisContext.CpuScheduler, CancellationToken = ct };
    }
}
