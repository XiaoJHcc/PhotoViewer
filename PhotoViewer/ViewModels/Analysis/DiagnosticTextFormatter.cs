using System.Globalization;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Design;

namespace PhotoViewer.ViewModels.Analysis;

/// <summary>
/// 诊断页共用文本格式化：DINO 与 CV 两个 presenter 输出同一份「标签：数值」刚体拟合文本，
/// 数值按固定小数位与不变文化格式化，判定标签取共享文案。
/// </summary>
internal static class DiagnosticTextFormatter
{
    /// <summary>把加权刚体拟合结果格式化为多行文本（研发判断用）。判定与缩略图“抖”徽标同源。</summary>
    public static string FormatRigidMotion(RigidMotionResult rigid, float diagonal)
    {
        float translateR = diagonal > 0 ? rigid.TranslationMagnitude / diagonal : 0f;
        string label = ShakeClassifier.FormatLabel(ShakeClassifier.Classify(rigid, diagonal));

        return string.Join('\n',
            Strings.Tools.DiagRigidSamples(rigid.SampleCount, Fixed(rigid.MaskRatio * 100f, 1)),
            Strings.Tools.DiagRigidWeight(Fixed(rigid.WeightSum, 1)),
            Strings.Tools.DiagRigidTranslation(
                Fixed(rigid.TranslationMagnitude, 2),
                Fixed(translateR * 100f, 3)),
            Strings.Tools.DiagRigidRotation(Fixed(rigid.RotationMagnitude, 3)),
            Strings.Tools.DiagRigidResidual(Fixed(rigid.ResidualRms, 2)),
            Strings.Tools.DiagRigidConsistencyGlobal(Fixed(rigid.DirectionalConsistency, 2)),
            Strings.Tools.DiagRigidConsistencyLocal(Fixed(rigid.RLocalP10, 2)),
            Strings.Tools.DiagRigidVerdict(label));
    }

    private static string Fixed(float value, int decimals)
        => value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
