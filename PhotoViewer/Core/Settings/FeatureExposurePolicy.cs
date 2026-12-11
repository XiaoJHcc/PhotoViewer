using System;

namespace PhotoViewer.Core.Settings;

/// <summary>
/// 产品功能开放策略：与设置持久化模型、底层数据库门面分离。
/// 当前版本不开放星级数据库的产品入口；未来开放时只翻转 <see cref="IsRatingDatabaseExposed"/>。
/// </summary>
public static class FeatureExposurePolicy
{
    /// <summary>是否向产品运行入口开放星级数据库（当前版本关闭）。</summary>
    public const bool IsRatingDatabaseExposed = false;

    private static readonly object Gate = new();
    private static bool? _ratingDatabaseExposedOverride;

    /// <summary>
    /// 当前产品运行入口是否实际开放星级数据库。测试可经内部接缝覆盖，产品恒取常量。
    /// </summary>
    public static bool IsRatingDatabaseAvailable
    {
        get
        {
            lock (Gate) return _ratingDatabaseExposedOverride ?? IsRatingDatabaseExposed;
        }
    }

    /// <summary>契约自检专用：临时覆盖产品开放策略；传 null 恢复常量。</summary>
    internal static IDisposable OverrideRatingDatabaseExposureForTest(bool exposed)
    {
        lock (Gate)
        {
            var previous = _ratingDatabaseExposedOverride;
            _ratingDatabaseExposedOverride = exposed;
            return new Restore(previous);
        }
    }

    private sealed class Restore(bool? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Gate) _ratingDatabaseExposedOverride = previous;
        }
    }
}
