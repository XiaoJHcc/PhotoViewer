using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace PhotoViewer.Core.Imaging;

/// <summary>
/// 预设缩放档位查询（IMAGE-04）：使用内置固定档位表取当前值之上/之下最近的一档。
/// 档位值与当前缩放同为物理倍率（百分比除以 100），比较容差 0.001。
/// </summary>
public static class ZoomPresets
{
    /// <summary>内置固定缩放倍率档位（12.5% / 25% / 33.333% / 50% / 75% / 100% / 200% / 400%）。</summary>
    public static ImmutableArray<double> Default { get; } =
        [0.125, 0.25, 0.33333, 0.5, 0.75, 1, 2, 4];

    /// <summary>比较当前倍率与档位时的容差。</summary>
    public const double Tolerance = 0.001;

    /// <summary>
    /// 按内置固定档位查询当前倍率之上/之下最近的一档；没有更远档时返回 null，调用方不动作。
    /// </summary>
    /// <param name="currentScale">当前物理倍率。</param>
    /// <param name="direction">正数放大、负数缩小；0 返回 null。</param>
    /// <returns>目标档位；没有符合方向的档位时返回 null。</returns>
    public static double? Next(double currentScale, int direction)
        => Next(Default, currentScale, direction);

    /// <summary>
    /// 查询当前倍率之上/之下最近的一档；没有更远档时返回 null，调用方不动作。
    /// </summary>
    /// <param name="presets">预设档位（物理倍率，允许乱序）。</param>
    /// <param name="currentScale">当前物理倍率。</param>
    /// <param name="direction">正数放大、负数缩小；0 返回 null。</param>
    /// <returns>目标档位；没有符合方向的档位时返回 null。</returns>
    public static double? Next(IEnumerable<double> presets, double currentScale, int direction)
    {
        if (direction == 0) return null;

        var ordered = presets.OrderBy(value => value).ToList();
        if (direction > 0)
        {
            foreach (var value in ordered)
            {
                if (value > currentScale + Tolerance) return value;
            }
        }
        else
        {
            for (int i = ordered.Count - 1; i >= 0; i--)
            {
                if (ordered[i] < currentScale - Tolerance) return ordered[i];
            }
        }

        return null;
    }
}
