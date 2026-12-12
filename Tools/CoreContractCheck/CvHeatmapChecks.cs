using PhotoViewer.Core.AI;

namespace CoreContractCheck;

/// <summary>
/// CV 派生层回归：直接核对 <see cref="CvHeatmap"/> 四个核心纯函数的真实输出
/// （锐度映射、抖动场掩膜与局部一致性、加权刚体拟合、配色分段），
/// 不复用 presenter 或位图渲染做自证，确认 AI-01 的派生口径与 AI-06 的阈值集中实现未漂移。
/// </summary>
internal static class CvHeatmapChecks
{
    private const int Grid = CvGridResult.GridSize;
    private static readonly int Plane = CvGridResult.PlaneLength;

    public static void Run(Checks c)
    {
        c.Section("CV 派生层：锐度场 / 抖动场 / 刚体拟合 / 配色");
        CheckSharpness(c);
        CheckShakeField(c);
        CheckRigidMotion(c);
        CheckColorForShake(c);
    }

    // ---------------------------------------------------------------
    // BuildSharpness：edge_width_p20 对数映射 × 对比度软因子
    // ---------------------------------------------------------------

    private static void CheckSharpness(Checks c)
    {
        var sharp = CvHeatmap.BuildSharpness(GridOf((scalar, _, _) => scalar switch
        {
            1 => CvHeatmap.WidthSharpPx,
            6 => CvHeatmap.ContrastHighEnd,
            _ => 0f,
        }));
        c.Equal("AI-01 锐度图长度 = 32×32", Plane, sharp.Length);
        c.True("AI-01 锐度：边宽 1.5px + 高对比映射为全亮 1",
            sharp.All(value => value == 1f), Sample(sharp));

        float expected = 0.6346319f;
        var mid = CvHeatmap.BuildSharpness(GridOf((scalar, _, _) => scalar switch
        {
            1 => 3f,
            6 => CvHeatmap.ContrastHighEnd,
            _ => 0f,
        }));
        c.True("AI-01 锐度：边宽 3px 对数映射约 0.6346",
            mid.All(value => Close(value, expected, 1e-4f)), Sample(mid));

        var severe = CvHeatmap.BuildSharpness(GridOf((scalar, _, _) => scalar switch
        {
            1 => CvHeatmap.WidthVisPx,
            6 => CvHeatmap.ContrastHighEnd,
            _ => 0f,
        }));
        c.True("AI-01 锐度：边宽 10px 映射为全暗 0",
            severe.All(value => value == 0f), Sample(severe));

        var clamped = CvHeatmap.BuildSharpness(GridOf((scalar, _, _) => scalar switch
        {
            1 => 25f,
            6 => CvHeatmap.ContrastHighEnd,
            _ => 0f,
        }));
        c.True("AI-01 锐度：超出全暗阈值仍钳制为 0",
            clamped.All(value => value == 0f), Sample(clamped));

        var invalid = CvHeatmap.BuildSharpness(GridOf((scalar, x, _) => scalar switch
        {
            1 => x switch { 0 => float.NaN, 1 => 0f, _ => -2f },
            6 => CvHeatmap.ContrastHighEnd,
            _ => 0f,
        }));
        c.True("AI-01 锐度：NaN / 0 / 负边宽按「无锐内容」映射为 0",
            invalid.All(value => value == 0f), Sample(invalid));

        var lowContrast = CvHeatmap.BuildSharpness(GridOf((scalar, _, _) => scalar switch
        {
            1 => CvHeatmap.WidthSharpPx,
            6 => CvHeatmap.ContrastLowEnd,
            _ => 0f,
        }));
        c.True("AI-01 锐度：对比度到软门控下端时整格为 0",
            lowContrast.All(value => value == 0f), Sample(lowContrast));

        var halfContrast = CvHeatmap.BuildSharpness(GridOf((scalar, _, _) => scalar switch
        {
            1 => CvHeatmap.WidthSharpPx,
            6 => (CvHeatmap.ContrastLowEnd + CvHeatmap.ContrastHighEnd) / 2f,
            _ => 0f,
        }));
        c.True("AI-01 锐度：对比度中点把全亮压到 0.5",
            halfContrast.All(value => Close(value, 0.5f, 1e-6f)), Sample(halfContrast));

        var nanContrast = CvHeatmap.BuildSharpness(GridOf((scalar, _, _) => scalar switch
        {
            1 => CvHeatmap.WidthSharpPx,
            6 => float.NaN,
            _ => 0f,
        }));
        c.True("AI-01 锐度：对比度 NaN 按无信号压到 0",
            nanContrast.All(value => value == 0f), Sample(nanContrast));
    }

    // ---------------------------------------------------------------
    // BuildShakeField：掩膜 / 原样拷贝 / 5×5 邻域 2θ 圆形均值 / 对角线
    // ---------------------------------------------------------------

    private static void CheckShakeField(Checks c)
    {
        var uniform = CvHeatmap.BuildShakeField(GridOf((scalar, _, _) => scalar switch
        {
            3 => 2f,
            4 => 0.25f,
            5 => 0.5f,
            6 => 200f,
            _ => 0f,
        }), 1000f);
        c.True("AI-01 抖动场：全格满足阈值时掩膜全开", uniform.Mask.All(mask => mask));
        c.True("AI-01 抖动场：方向与绝对边宽原样保留",
            uniform.Direction.All(value => value == 0.25f) && uniform.Width.All(value => value == 2f));
        c.True("AI-01 抖动场：对比度标量原样保留", uniform.Contrast.All(value => value == 200f));
        c.Equal("AI-01 抖动场：对角线随入参写入", 1000f, uniform.Diagonal);
        c.True("AI-01 抖动场：统一方向邻域 2θ 均值 = 1",
            uniform.LocalConsistency.All(value => Close(value, 1f, 1e-6f)), Sample(uniform.LocalConsistency));

        var parity = CvHeatmap.BuildShakeField(GridOf((scalar, x, _) => scalar switch
        {
            3 => 2f,
            4 => (x & 1) == 0 ? 0f : MathF.PI / 2f,
            5 => 0.5f,
            6 => 200f,
            _ => 0f,
        }), 1000f);
        int center = (Grid / 2) * Grid + Grid / 2;
        c.True("AI-01 抖动场：正交方向 15:10 的 2θ 圆形均值 = 0.2",
            Close(parity.LocalConsistency[center], 0.2f, 1e-5f),
            $"实际 {parity.LocalConsistency[center]:0.######}");

        var polarity = CvHeatmap.BuildShakeField(GridOf((scalar, x, _) => scalar switch
        {
            3 => 2f,
            4 => (x & 1) == 0 ? 0f : MathF.PI,
            5 => 0.5f,
            6 => 200f,
            _ => 0f,
        }), 1000f);
        c.True("AI-01 抖动场：0 与 π 同向（无极性）圆形均值 = 1",
            Close(polarity.LocalConsistency[center], 1f, 1e-5f),
            $"实际 {polarity.LocalConsistency[center]:0.######}");

        var edge = GridOf((_, _, _) => float.NaN);
        int widthOk = Index(1, 1), widthLow = Index(5, 1), anisoLow = Index(9, 1),
            anisoEdge = Index(13, 1), contrastLow = Index(17, 1), contrastEdge = Index(21, 1),
            directionNaN = Index(25, 1), widthNaN = Index(29, 1), contrastNaN = Index(2, 5);
        SetCell(edge, 3, widthOk, 0.34f); SetCell(edge, 4, widthOk, 0.1f); SetCell(edge, 5, widthOk, 0.5f); SetCell(edge, 6, widthOk, 200f);
        SetCell(edge, 3, widthLow, 0.32f); SetCell(edge, 4, widthLow, 0.1f); SetCell(edge, 5, widthLow, 0.5f); SetCell(edge, 6, widthLow, 200f);
        SetCell(edge, 3, anisoLow, 2f); SetCell(edge, 4, anisoLow, 0.1f); SetCell(edge, 5, anisoLow, 0.19f); SetCell(edge, 6, anisoLow, 200f);
        SetCell(edge, 3, anisoEdge, 2f); SetCell(edge, 4, anisoEdge, 0.1f); SetCell(edge, 5, anisoEdge, 0.20f); SetCell(edge, 6, anisoEdge, 200f);
        SetCell(edge, 3, contrastLow, 2f); SetCell(edge, 4, contrastLow, 0.1f); SetCell(edge, 5, contrastLow, 0.5f); SetCell(edge, 6, contrastLow, CvHeatmap.ContrastLowEnd);
        SetCell(edge, 3, contrastEdge, 2f); SetCell(edge, 4, contrastEdge, 0.1f); SetCell(edge, 5, contrastEdge, 0.5f); SetCell(edge, 6, contrastEdge, 61f);
        SetCell(edge, 3, directionNaN, 2f); SetCell(edge, 5, directionNaN, 0.5f); SetCell(edge, 6, directionNaN, 200f);
        SetCell(edge, 4, widthNaN, 0.1f); SetCell(edge, 5, widthNaN, 0.5f); SetCell(edge, 6, widthNaN, 200f);
        SetCell(edge, 3, contrastNaN, 2f); SetCell(edge, 4, contrastNaN, 0.1f); SetCell(edge, 5, contrastNaN, 0.5f);

        var boundary = CvHeatmap.BuildShakeField(edge, 1000f);
        c.True("AI-01 抖动场：drag_r 达到最低显示阈值入掩膜",
            boundary.Mask[widthOk], "0.34px / 1000px 被排除");
        c.True("AI-01 抖动场：drag_r 低于最低显示阈值被排除",
            !boundary.Mask[widthLow], "0.32px / 1000px 进入掩膜");
        c.True("AI-01 抖动场：各向异性低于下限被排除",
            !boundary.Mask[anisoLow], "0.19 进入掩膜");
        c.True("AI-01 抖动场：各向异性等于下限入掩膜",
            boundary.Mask[anisoEdge], "0.20 被排除");
        c.True("AI-01 抖动场：对比度等于软门控下端被排除",
            !boundary.Mask[contrastLow], "对比度 60 进入掩膜");
        c.True("AI-01 抖动场：对比度高于软门控下端入掩膜",
            boundary.Mask[contrastEdge], "对比度 61 被排除");
        c.True("AI-01 抖动场：方向 NaN 被排除且原值保留",
            !boundary.Mask[directionNaN] && float.IsNaN(boundary.Direction[directionNaN]),
            "方向 NaN 未被排除或被改写");
        c.True("AI-01 抖动场：边宽 NaN 被排除且原值保留",
            !boundary.Mask[widthNaN] && float.IsNaN(boundary.Width[widthNaN]),
            "边宽 NaN 未被排除或被改写");
        c.True("AI-01 抖动场：对比度 NaN 被排除",
            !boundary.Mask[contrastNaN], "对比度 NaN 进入掩膜");
        c.True("AI-01 抖动场：邻域有效格不足 5 时 R_local 为 NaN",
            boundary.LocalConsistency.All(float.IsNaN), "出现非 NaN 的 R_local");

        var zeroDiagonal = CvHeatmap.BuildShakeField(GridOf((scalar, _, _) => scalar switch
        {
            3 => 0.1f,
            4 => 0f,
            5 => 0.5f,
            6 => 200f,
            _ => 0f,
        }), 0f);
        c.True("AI-01 抖动场：对角线为 0 时不按相对宽排除",
            zeroDiagonal.Mask.All(mask => mask), "零对角线把有效格排除");
        c.Equal("AI-01 抖动场：零对角线原样写入", 0f, zeroDiagonal.Diagonal);
    }

    // ---------------------------------------------------------------
    // FitRigidMotion：权重梯形 / 样本数门限 / R_local p10 / 解算数值
    // ---------------------------------------------------------------

    private static void CheckRigidMotion(Checks c)
    {
        const float diagonal = 1000f;
        var magnitude = MathF.Sqrt(1.2f * 1.2f + 0.3f * 0.3f);
        var width = Filled(magnitude);
        var direction = Filled(MathF.Atan2(0.3f, 1.2f));
        var local = new float[Plane];
        for (int i = 0; i < Plane; i++) local[i] = i / (float)Plane;
        var rigid = CvHeatmap.FitRigidMotion(Field(width, direction, Filled(200f), diagonal, local: local));

        c.Equal("AI-01 刚体拟合：全格有效时样本数 = 1024", Plane, rigid.SampleCount);
        c.True("AI-01 刚体拟合：核心置信区权重恒为 1（Σw = 1024）",
            Close(rigid.WeightSum, Plane, 1e-3f), $"实际 Σw {rigid.WeightSum:0.###}");
        c.True("AI-01 刚体拟合：统一平移恢复 |T| = 1.2369px",
            Close(rigid.TranslationMagnitude, magnitude, 1e-4f),
            $"实际 |T| {rigid.TranslationMagnitude:0.######}");
        c.True("AI-01 刚体拟合：纯平移的旋转分量 ≈ 0",
            rigid.RotationMagnitude < 1e-6f, $"实际 |ω| {rigid.RotationMagnitude:0.######}");
        c.True("AI-01 刚体拟合：模型一致的场残差 RMS ≈ 0",
            rigid.ResidualRms < 1e-6f, $"实际 rms {rigid.ResidualRms:0.######}");
        c.True("AI-01 刚体拟合：统一方向的 R_global = 1",
            Close(rigid.DirectionalConsistency, 1f, 1e-6f),
            $"实际 R_global {rigid.DirectionalConsistency:0.######}");
        c.True("AI-01 刚体拟合：纯平移的旋转能量占比 ≈ 0",
            rigid.OmegaPxRatio < 1e-6f, $"实际占比 {rigid.OmegaPxRatio:0.######}");
        c.Equal("AI-01 刚体拟合：有效格占比 = 1", 1f, rigid.MaskRatio);
        c.True("AI-01 刚体拟合：R_local p10 取第 10 百分位（102/1024）",
            Close(rigid.RLocalP10, 102f / Plane, 1e-6f), $"实际 {rigid.RLocalP10:0.######}");

        var ramp = CvHeatmap.FitRigidMotion(Field(Filled(0.4f), Filled(0f), Filled(200f), diagonal));
        c.True("AI-01 刚体拟合：drag_r 落权重斜坡时按梯形权重累加",
            Close(ramp.WeightSum, 1024f * 0.4117647f, 0.01f), $"实际 Σw {ramp.WeightSum:0.###}");
        c.True("AI-01 刚体拟合：斜坡权重不改变平移解",
            Close(ramp.TranslationMagnitude, 0.4f, 1e-5f), $"实际 |T| {ramp.TranslationMagnitude:0.######}");

        var belowMin = CvHeatmap.FitRigidMotion(Field(Filled(0.2f), Filled(0f), Filled(200f), diagonal));
        c.Equal("AI-01 刚体拟合：低于最低显示阈值的格不参与", 0, belowMin.SampleCount);
        c.Equal("AI-01 刚体拟合：全部被排除时 Σw = 0", 0f, belowMin.WeightSum);

        var aboveMax = CvHeatmap.FitRigidMotion(Field(Filled(5f), Filled(0f), Filled(200f), diagonal));
        c.Equal("AI-01 刚体拟合：超过最大有效拖影段的格不参与", 0, aboveMax.SampleCount);

        var five = new bool[Plane];
        for (int i = 0; i < 5; i++) five[i] = true;
        var insufficient = CvHeatmap.FitRigidMotion(
            Field(Filled(1.5f), Filled(0f), Filled(200f), diagonal, mask: five));
        c.Equal("AI-01 刚体拟合：5 个有效格判信息不足（不求解）", 5, insufficient.SampleCount);
        c.True("AI-01 刚体拟合：信息不足时仍回报有效格占比",
            Close(insufficient.MaskRatio, 5f / Plane, 1e-7f), $"实际 {insufficient.MaskRatio:0.######}");
        c.Equal("AI-01 刚体拟合：信息不足时 Σw = 0", 0f, insufficient.WeightSum);

        var six = new bool[Plane];
        for (int i = 0; i < 6; i++) six[i] = true;
        var minimum = CvHeatmap.FitRigidMotion(
            Field(Filled(1.5f), Filled(0f), Filled(200f), diagonal, mask: six));
        c.Equal("AI-01 刚体拟合：6 个有效格进入求解", 6, minimum.SampleCount);
        c.True("AI-01 刚体拟合：6 个有效格的 Σw = 6", Close(minimum.WeightSum, 6f, 1e-5f),
            $"实际 Σw {minimum.WeightSum:0.###}");
        c.True("AI-01 刚体拟合：6 个有效格的平移解 = 1.5px",
            Close(minimum.TranslationMagnitude, 1.5f, 1e-5f), $"实际 |T| {minimum.TranslationMagnitude:0.######}");

        var noContrast = CvHeatmap.FitRigidMotion(
            Field(Filled(1.5f), Filled(0f), [], diagonal));
        c.Equal("AI-01 刚体拟合：对比度缺省（旧数据）按权重 1 参与", Plane, noContrast.SampleCount);

        var nanContrast = CvHeatmap.FitRigidMotion(
            Field(Filled(1.5f), Filled(0f), Filled(float.NaN), diagonal));
        c.Equal("AI-01 刚体拟合：对比度 NaN 的格被排除", 0, nanContrast.SampleCount);

        var zeroDiagonal = CvHeatmap.FitRigidMotion(Field(Filled(1.5f), Filled(0f), Filled(200f), 0f));
        c.Equal("AI-01 刚体拟合：对角线为 0 直接返回空结果", 0, zeroDiagonal.SampleCount);
        c.Equal("AI-01 刚体拟合：空结果不含权重", 0f, zeroDiagonal.WeightSum);
    }

    // ---------------------------------------------------------------
    // ColorForShake：亮度 sweet spot × R_local 色相段 × 对比度软因子
    // ---------------------------------------------------------------

    private static void CheckColorForShake(Checks c)
    {
        c.Equal("AI-01 配色：R_local NaN 归暗灰段", (90, 90, 90), CvHeatmap.ColorForShake(0.001f, float.NaN));
        c.Equal("AI-01 配色：R_local < 低阈归暗灰段", (90, 90, 90), CvHeatmap.ColorForShake(0.001f, 0.20f));
        c.Equal("AI-01 配色：R_local 落在低阈边界进入黄绿段", (110, 130, 40), CvHeatmap.ColorForShake(0.001f, CvHeatmap.RLocalLow));
        c.Equal("AI-01 配色：R_local 黄绿段中点线性插值", (155, 175, 50), CvHeatmap.ColorForShake(0.001f, 0.425f));
        c.Equal("AI-01 配色：R_local 落在高阈边界进入鲜红段", (250, 70, 30), CvHeatmap.ColorForShake(0.001f, CvHeatmap.RLocalHigh));
        c.Equal("AI-01 配色：R_local = 1 取鲜橙端", (255, 150, 50), CvHeatmap.ColorForShake(0.001f, 1f));
        c.Equal("AI-01 配色：对比度软因子按比例压暗", (128, 75, 25), CvHeatmap.ColorForShake(0.001f, 1f, 0.5f));
        c.Equal("AI-01 配色：低拖影段亮度压到 0.45", (40, 40, 40), CvHeatmap.ColorForShake(0.0001f, float.NaN));
        c.Equal("AI-01 配色：长拖影段亮度回落 0.45", (40, 40, 40), CvHeatmap.ColorForShake(0.005f, float.NaN));
        c.Equal("AI-01 配色：长拖影回落段按线性亮度插值", (65, 65, 65), CvHeatmap.ColorForShake(0.003f, float.NaN));
        c.Equal("AI-01 配色：低拖影斜坡段按线性亮度插值", (61, 61, 61), CvHeatmap.ColorForShake(0.0004f, float.NaN));
    }

    // ---------------------------------------------------------------
    // 构造工具
    // ---------------------------------------------------------------

    private static CvGridResult GridOf(Func<int, int, int, float> value)
    {
        var data = new float[CvGridResult.DataLength];
        for (int scalar = 0; scalar < CvGridResult.ScalarCount; scalar++)
        {
            for (int i = 0; i < Plane; i++)
            {
                data[scalar * Plane + i] = value(scalar, i % Grid, i / Grid);
            }
        }

        return new CvGridResult { Data = data };
    }

    private static int Index(int x, int y) => y * Grid + x;

    private static void SetCell(CvGridResult grid, int scalar, int index, float value)
        => grid.Data[scalar * Plane + index] = value;

    private static float[] Filled(float value)
    {
        var array = new float[Plane];
        Array.Fill(array, value);
        return array;
    }

    private static ShakeField Field(
        float[] width,
        float[] direction,
        float[] contrast,
        float diagonal,
        bool[]? mask = null,
        float[]? local = null)
        => new()
        {
            Width = width,
            Direction = direction,
            Contrast = contrast,
            Mask = mask ?? Enumerable.Repeat(true, Plane).ToArray(),
            LocalConsistency = local ?? new float[Plane],
            Diagonal = diagonal,
        };

    private static bool Close(float actual, float expected, float tolerance)
        => MathF.Abs(actual - expected) <= tolerance;

    private static string Sample(float[] values)
    {
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        int nan = 0;
        foreach (float value in values)
        {
            if (float.IsNaN(value)) { nan++; continue; }
            if (value < min) min = value;
            if (value > max) max = value;
        }

        return $"长度 {values.Length}，NaN {nan}，范围 [{min:0.######}, {max:0.######}]";
    }
}
