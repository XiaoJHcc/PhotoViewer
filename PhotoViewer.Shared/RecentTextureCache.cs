using System;
using System.Collections.Generic;

namespace PhotoViewer.Shared;

/// <summary>
/// 平台中立的 GPU 最近纹理缓存状态机（CACHE-08）：
/// 统一维护当前纹理、弱引用最近窗口 LRU（默认 <see cref="TextureCacheGeometry.RecentCapacity"/> 份）、
/// 同尺寸空纹理复用池、估算字节记账与压力修剪策略；具体 GPU 资源分配/上传/释放由平台渲染宿主提供。
/// <para>本类型不自带锁，由宿主在其渲染锁或 UI 线程上调用，避免在持锁期间回调内存管家造成倒锁。</para>
/// <para>绝不持有 CPU 像素载体强引用：存活判定由宿主经弱引用回调提供。</para>
/// </summary>
/// <typeparam name="TEntry">绑定了来源弱引用与尺寸元数据的已上传纹理条目。</typeparam>
/// <typeparam name="TSpare">空纹理复用池中存放的空闲纹理句柄或条目。</typeparam>
public class RecentTextureCache<TEntry, TSpare>
    where TEntry : class
    where TSpare : class
{
    private readonly List<TEntry> _recent;
    private readonly List<TSpare> _spares;
    private readonly int _recentCapacity;
    private readonly int _spareCapacity;
    private readonly long _maxSpareEntryBytes;
    private readonly bool _includeSpareInRecentBudget;
    private readonly Func<TEntry, long> _entryBytes;
    private readonly Func<TSpare, long> _spareBytes;
    private readonly Func<TEntry, bool> _isEntryAlive;
    private readonly Func<TEntry, TSpare?> _tryExtractSpare;
    private readonly Action<TEntry> _releaseEntry;
    private readonly Action<TSpare> _releaseSpare;

    /// <summary>当前上屏纹理；无图时为 null。</summary>
    public TEntry? Current { get; private set; }

    /// <summary>最近缓存中的纹理份数（不含当前与空纹理池）。</summary>
    public int RecentCount => _recent.Count;

    /// <summary>空纹理复用池中的纹理份数。</summary>
    public int SpareCount => _spares.Count;

    /// <summary>当前纹理估算字节。</summary>
    public long CurrentBytes => Current is null ? 0 : _entryBytes(Current);

    /// <summary>最近缓存估算字节（不含当前与空纹理池）。</summary>
    public long RecentBytes
    {
        get
        {
            long total = 0;
            for (int i = 0; i < _recent.Count; i++) total += _entryBytes(_recent[i]);
            return total;
        }
    }

    /// <summary>空纹理复用池估算字节。</summary>
    public long SpareBytes
    {
        get
        {
            long total = 0;
            for (int i = 0; i < _spares.Count; i++) total += _spareBytes(_spares[i]);
            return total;
        }
    }

    /// <summary>当前纹理、最近缓存与空纹理复用池的总估算字节。</summary>
    public long TotalBytes => CurrentBytes + RecentBytes + SpareBytes;

    /// <summary>
    /// 构造 GPU 最近纹理缓存状态机。
    /// </summary>
    /// <param name="entryBytes">计算已上传纹理条目的估算字节（含 mip 链）。</param>
    /// <param name="spareBytes">计算空纹理池项的估算字节。</param>
    /// <param name="isEntryAlive">检查条目的来源弱引用是否仍存活。</param>
    /// <param name="tryExtractSpare">
    /// 将待退役条目转为可入空池的对象（例如解绑来源弱引用或提取底层纹理）；返回 null 时直接释放原条目。
    /// </param>
    /// <param name="releaseEntry">释放条目及其底层 GPU 纹理。</param>
    /// <param name="releaseSpare">释放空纹理池中的 GPU 纹理。</param>
    /// <param name="recentCapacity">非当前最近缓存张数上限，默认 <see cref="TextureCacheGeometry.RecentCapacity"/>。</param>
    /// <param name="spareCapacity">空纹理复用池张数上限（0 表示禁用复用池）。</param>
    /// <param name="maxSpareEntryBytes">允许进入空纹理复用池的单张字节上限。</param>
    /// <param name="includeSpareInRecentBudget">
    /// 是否将空纹理池字节计入最近纹理字节预算；为 true 时超限先清最旧空纹理再淘汰最久最近纹理。
    /// </param>
    public RecentTextureCache(
        Func<TEntry, long> entryBytes,
        Func<TSpare, long> spareBytes,
        Func<TEntry, bool> isEntryAlive,
        Func<TEntry, TSpare?> tryExtractSpare,
        Action<TEntry> releaseEntry,
        Action<TSpare> releaseSpare,
        int recentCapacity = TextureCacheGeometry.RecentCapacity,
        int spareCapacity = 1,
        long maxSpareEntryBytes = long.MaxValue,
        bool includeSpareInRecentBudget = false)
    {
        ArgumentNullException.ThrowIfNull(entryBytes);
        ArgumentNullException.ThrowIfNull(spareBytes);
        ArgumentNullException.ThrowIfNull(isEntryAlive);
        ArgumentNullException.ThrowIfNull(tryExtractSpare);
        ArgumentNullException.ThrowIfNull(releaseEntry);
        ArgumentNullException.ThrowIfNull(releaseSpare);
        if (recentCapacity < 0) throw new ArgumentOutOfRangeException(nameof(recentCapacity));
        if (spareCapacity < 0) throw new ArgumentOutOfRangeException(nameof(spareCapacity));
        if (maxSpareEntryBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxSpareEntryBytes));

        _entryBytes = entryBytes;
        _spareBytes = spareBytes;
        _isEntryAlive = isEntryAlive;
        _tryExtractSpare = tryExtractSpare;
        _releaseEntry = releaseEntry;
        _releaseSpare = releaseSpare;
        _recentCapacity = recentCapacity;
        _spareCapacity = spareCapacity;
        _maxSpareEntryBytes = maxSpareEntryBytes;
        _includeSpareInRecentBudget = includeSpareInRecentBudget;
        _recent = new List<TEntry>(recentCapacity);
        _spares = new List<TSpare>(spareCapacity);
    }

    /// <summary>检查当前纹理或最近缓存中是否存在满足条件的条目（不改变缓存状态）。</summary>
    public bool Contains(Func<TEntry, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (Current is not null && predicate(Current)) return true;
        for (int i = _recent.Count - 1; i >= 0; i--)
        {
            if (predicate(_recent[i])) return true;
        }
        return false;
    }

    /// <summary>在最近缓存中查找并摘取匹配条目（从最近使用端向前搜索）；不检查 <see cref="Current"/>。</summary>
    public TEntry? TryTakeRecent(Func<TEntry, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        for (int i = _recent.Count - 1; i >= 0; i--)
        {
            var candidate = _recent[i];
            if (!predicate(candidate)) continue;
            _recent.RemoveAt(i);
            return candidate;
        }
        return null;
    }

    /// <summary>在空纹理复用池中查找并摘取匹配条目。</summary>
    public TSpare? TryTakeSpare(Func<TSpare, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        for (int i = 0; i < _spares.Count; i++)
        {
            var spare = _spares[i];
            if (!predicate(spare)) continue;
            _spares.RemoveAt(i);
            return spare;
        }
        return null;
    }

    /// <summary>
    /// 仅替换 <see cref="Current"/> 引用并返回被换下的旧当前纹理，由调用方在执行平台解绑后再调用
    /// <see cref="Remember"/> 处理旧纹理。当 <paramref name="next"/> 与当前同一引用时返回 null。
    /// </summary>
    public TEntry? ReplaceCurrentOnly(TEntry? next)
    {
        var previous = Current;
        if (ReferenceEquals(previous, next)) return null;
        Current = next;
        return previous;
    }

    /// <summary>
    /// 切换当前纹理并将换下的旧纹理按策略收入最近缓存、转入空池或释放。
    /// 当 <paramref name="next"/> 与当前同一引用时不做任何变更。
    /// </summary>
    /// <param name="next">新的当前纹理，null 表示清空当前显示。</param>
    /// <param name="retain">当前压力与恢复状态是否允许保留非当前纹理与空池。</param>
    /// <param name="recentByteCap">非当前最近缓存字节上限（≤0 表示不保留任何非当前条目）。</param>
    /// <param name="beforeRetirePrevious">换下旧纹理后、收入缓存或释放前的可选平台钩子（如解绑管线槽位）。</param>
    public void SwapCurrent(
        TEntry? next,
        bool retain,
        long recentByteCap,
        Action<TEntry>? beforeRetirePrevious = null)
    {
        var previous = ReplaceCurrentOnly(next);
        if (previous is null) return;
        beforeRetirePrevious?.Invoke(previous);
        Remember(previous, retain, recentByteCap);
    }

    /// <summary>将换下的纹理按当前保留策略与字节上限收入最近缓存，或退役/释放。</summary>
    public void Remember(TEntry entry, bool retain, long recentByteCap)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!retain)
        {
            TrimRecentAndSpares();
            _releaseEntry(entry);
            return;
        }

        PruneDeadRecent();
        if (!_isEntryAlive(entry))
        {
            Retire(entry);
            EnforceByteLimit(recentByteCap);
            return;
        }

        if (_recentCapacity == 0)
        {
            Retire(entry);
            EnforceByteLimit(recentByteCap);
            return;
        }

        _recent.Add(entry);
        while (_recent.Count > _recentCapacity)
        {
            var oldest = _recent[0];
            _recent.RemoveAt(0);
            Retire(oldest);
        }

        EnforceByteLimit(recentByteCap);
    }

    /// <summary>按给定的字节上限裁剪非当前最近缓存（含按需裁剪空纹理池）。</summary>
    public void EnforceByteLimit(long recentByteCap)
    {
        long limit = Math.Max(0, recentByteCap);
        if (_includeSpareInRecentBudget)
        {
            long total = RecentBytes + SpareBytes;
            while (total > limit && _spares.Count > 0)
            {
                var oldestSpare = _spares[0];
                _spares.RemoveAt(0);
                total -= _spareBytes(oldestSpare);
                _releaseSpare(oldestSpare);
            }

            while (total > limit && _recent.Count > 0)
            {
                var oldest = _recent[0];
                _recent.RemoveAt(0);
                total -= _entryBytes(oldest);
                _releaseEntry(oldest);
            }
            return;
        }

        long recentBytes = RecentBytes;
        while (recentBytes > limit && _recent.Count > 0)
        {
            var oldest = _recent[0];
            _recent.RemoveAt(0);
            recentBytes -= _entryBytes(oldest);
            Retire(oldest);
        }
    }

    /// <summary>
    /// 压力修剪：清空全部非当前最近纹理与空纹理复用池，保留 <see cref="Current"/>。
    /// </summary>
    /// <param name="releaseResources">
    /// 为 true 时对每个被清除项调用释放委托；图形上下文已销毁（如 EGL 丢失）时传 false 仅清空托管表。
    /// </param>
    public void TrimRecentAndSpares(bool releaseResources = true)
    {
        if (releaseResources)
        {
            for (int i = 0; i < _recent.Count; i++) _releaseEntry(_recent[i]);
            for (int i = 0; i < _spares.Count; i++) _releaseSpare(_spares[i]);
        }
        _recent.Clear();
        _spares.Clear();
    }

    /// <summary>
    /// 清空全部缓存（含 <see cref="Current"/>、最近缓存与空纹理复用池），用于宿主销毁或图形上下文重建。
    /// </summary>
    public void ClearAll(bool releaseResources = true)
    {
        var current = Current;
        Current = null;
        if (releaseResources && current is not null) _releaseEntry(current);
        TrimRecentAndSpares(releaseResources);
    }

    private void PruneDeadRecent()
    {
        for (int i = _recent.Count - 1; i >= 0; i--)
        {
            if (_isEntryAlive(_recent[i])) continue;
            var dead = _recent[i];
            _recent.RemoveAt(i);
            Retire(dead);
        }
    }

    private void Retire(TEntry entry)
    {
        if (_spareCapacity > 0 && _spares.Count < _spareCapacity && _entryBytes(entry) <= _maxSpareEntryBytes)
        {
            var spare = _tryExtractSpare(entry);
            if (spare is not null)
            {
                _spares.Add(spare);
                return;
            }
        }
        _releaseEntry(entry);
    }
}

/// <summary>已上传条目与空纹理复用池共用同一类型的便捷特化。</summary>
public sealed class RecentTextureCache<TEntry> : RecentTextureCache<TEntry, TEntry>
    where TEntry : class
{
    public RecentTextureCache(
        Func<TEntry, long> entryBytes,
        Func<TEntry, bool> isEntryAlive,
        Action<TEntry> releaseEntry,
        Action<TEntry>? prepareSpare = null,
        int recentCapacity = TextureCacheGeometry.RecentCapacity,
        int spareCapacity = 1,
        long maxSpareEntryBytes = long.MaxValue,
        bool includeSpareInRecentBudget = false)
        : base(
            entryBytes,
            entryBytes,
            isEntryAlive,
            entry =>
            {
                prepareSpare?.Invoke(entry);
                return entry;
            },
            releaseEntry,
            releaseEntry,
            recentCapacity,
            spareCapacity,
            maxSpareEntryBytes,
            includeSpareInRecentBudget)
    {
    }
}
