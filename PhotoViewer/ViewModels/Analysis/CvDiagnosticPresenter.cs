using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.ViewModels.Analysis;

/// <summary>标准版 CV 诊断页：只读既有 CV 或对当前照片显式现算，不写数据库。</summary>
public sealed class CvDiagnosticPresenter : IDisposable
{
    private static readonly ILogger Log = AppLog.For<CvDiagnosticPresenter>();

    private const int ThumbnailShortSide = 560;
    public const int CvGridPixels = CvGridResult.GridSize;

    private readonly List<AnalysisTile> _tiles;
    private readonly AnalysisTile _thumbnailTile;
    private readonly AnalysisTile _sharpnessTile;
    private readonly AnalysisTile _shakeTile;
    private CancellationTokenSource? _cts;
    private DecodedImage? _thumbnail;
    private DecodedImage? _sharpness;
    private (RigidMotionResult Fit, float Diagonal)? _lastRigid;
    private bool _hasLoadedFile;
    private bool _disposed;

    public CvDiagnosticPresenter()
    {
        _thumbnailTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileThumbnail) { Caption = Strings.Tools.DiagTileThumbnail, Placeholder = null };
        _sharpnessTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileSharpness) { Caption = Strings.Tools.DiagTileSharpness, Placeholder = null };
        _shakeTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileShake) { Caption = Strings.Tools.DiagTileShake, Placeholder = null };
        _tiles = [_thumbnailTile, _sharpnessTile, _shakeTile];
    }

    public IReadOnlyList<AnalysisTile> Tiles => _tiles;
    public AnalysisTile ThumbnailTile => _thumbnailTile;
    public AnalysisTile SharpnessTile => _sharpnessTile;
    public AnalysisTile ShakeTile => _shakeTile;
    public string Status { get; private set; } = Strings.Tools.DiagStatusNotLoaded;
    public bool IsBusy { get; private set; }
    public double AspectRatio { get; private set; } = 1.0;
    public double? CrosshairU { get; private set; }
    public double? CrosshairV { get; private set; }
    public string RigidMotionText { get; private set; } = Strings.Tools.DiagStatusNotLoaded;
    public event Action? Changed;
    public event Action? CrosshairChanged;

    public void SetSource(ImageFile? file)
    {
        var previous = _cts;
        previous?.Cancel();
        previous?.Dispose();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = LoadAsync(file, cts.Token);
    }

    public void Cancel()
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();
        cts?.Dispose();
        if (UiDispatcher.CheckAccess()) ClearAll(Strings.Tools.DiagStatusNotLoaded);
        else UiDispatcher.Post(() => ClearAll(Strings.Tools.DiagStatusNotLoaded));
    }

    public void OnTileClicked(double u, double v)
    {
        CrosshairU = Math.Clamp(u, 0, 1);
        CrosshairV = Math.Clamp(v, 0, 1);
        CrosshairChanged?.Invoke();
    }

    public void ClearCrosshair()
    {
        if (CrosshairU == null && CrosshairV == null) return;
        CrosshairU = null;
        CrosshairV = null;
        CrosshairChanged?.Invoke();
    }

    private async Task LoadAsync(ImageFile? file, CancellationToken ct)
    {
        if (file == null)
        {
            Post(() => ClearAll(Strings.Tools.DiagStatusNotLoaded), ct);
            return;
        }

        UiDispatcher.Post(() =>
        {
            if (ct.IsCancellationRequested) return;
            IsBusy = true;
            Status = Strings.Tools.DiagStatusComputing(file.Name);
            Changed?.Invoke();
        });

        DecodedImage? thumbnail = null;
        DecodedImage? cvBitmap = null;
        DecodedImage? sharpness = null;
        bool handedOff = false;
        try
        {
            var cached = await AnalysisDataReader.TryReadAsync(file, ct).ConfigureAwait(false);
            bool hasCachedCv = cached.Cv != null && cached.CvImageWidth > 0 && cached.CvImageHeight > 0;
            var thumbnailTask = ThumbnailService.GetThumbnailAsync(file.File, ThumbnailShortSide);
            if (hasCachedCv)
            {
                thumbnail = await thumbnailTask.ConfigureAwait(false);
            }
            else
            {
                var cvTask = BitmapLoader.GetBitmapAsync(file.File);
                await Task.WhenAll(thumbnailTask, cvTask).ConfigureAwait(false);
                thumbnail = thumbnailTask.Result;
                cvBitmap = cvTask.Result;
            }
            if (thumbnail == null)
            {
                Post(() => ClearAll(Strings.Tools.DiagStatusUndecodable), ct);
                return;
            }

            ct.ThrowIfCancellationRequested();
            CvGridResult cv;
            int cvW;
            int cvH;
            if (hasCachedCv)
            {
                cv = cached.Cv!;
                cvW = cached.CvImageWidth;
                cvH = cached.CvImageHeight;
            }
            else
            {
                using var cvSource = ColorEngine.ToAnalysisSrgb8(cvBitmap ?? thumbnail);
                cv = cached.Cv ?? await CvGridExtractor.ExtractAsync(cvSource, ct).ConfigureAwait(false);
                cvW = cached.Cv != null && cached.CvImageWidth > 0 ? cached.CvImageWidth : cvSource.Width;
                cvH = cached.Cv != null && cached.CvImageHeight > 0 ? cached.CvImageHeight : cvSource.Height;
            }
            float diagonal = MathF.Sqrt((float)cvW * cvW + (float)cvH * cvH);
            sharpness = HeatmapBitmapBuilder.BuildViridis(CvHeatmap.BuildSharpness(cv), CvGridPixels, CvGridPixels);
            var shakeField = CvHeatmap.BuildShakeField(cv, diagonal);
            var rigidFit = CvHeatmap.FitRigidMotion(shakeField);
            var rigidText = DiagnosticTextFormatter.FormatRigidMotion(rigidFit, diagonal);
            double ratio = thumbnail.Height > 0 ? (double)thumbnail.Width / thumbnail.Height : 1.0;

            var ownedThumbnail = thumbnail;
            handedOff = true;
            Post(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    ownedThumbnail.Dispose();
                    sharpness?.Dispose();
                    return;
                }
                SwapThumbnail(ownedThumbnail);
                AspectRatio = ratio > 0 ? ratio : 1.0;
                CrosshairU = null;
                CrosshairV = null;
                SwapSharpness(sharpness);
                _shakeTile.ShakeField = shakeField;
                _lastRigid = (rigidFit, diagonal);
                _hasLoadedFile = true;
                RigidMotionText = rigidText;
                Status = file.Name;
                IsBusy = false;
                Changed?.Invoke();
                CrosshairChanged?.Invoke();
            }, CancellationToken.None);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.LogError(ex, "[CvDiagnosticPresenter] 诊断计算失败");
            Post(() => ClearAll(Strings.Tools.DiagStatusFailed(StatusMessages.ReasonFor(ex))), ct);
        }
        finally
        {
            if (!handedOff)
            {
                thumbnail?.Dispose();
                sharpness?.Dispose();
            }
            cvBitmap?.Release();
        }
    }

    private void SwapThumbnail(DecodedImage next)
    {
        var old = _thumbnail;
        _thumbnail = next;
        _thumbnailTile.Source = next;
        _shakeTile.Background = next;
        if (old != null) UiDispatcher.Post(old.Dispose);
    }

    private void SwapSharpness(DecodedImage? next)
    {
        var old = _sharpness;
        _sharpness = next;
        _sharpnessTile.Source = next;
        _sharpnessTile.Placeholder = next == null ? Strings.Analysis.StateNotExtracted : null;
        if (old != null) UiDispatcher.Post(old.Dispose);
    }

    /// <summary>语言切换后刷新瓦片标题、占位与刚体分析文本。</summary>
    public void RefreshLocalization()
    {
        if (_disposed) return;
        _thumbnailTile.ShortLabel = _thumbnailTile.Caption = Strings.Tools.DiagTileThumbnail;
        _sharpnessTile.ShortLabel = _sharpnessTile.Caption = Strings.Tools.DiagTileSharpness;
        _shakeTile.ShortLabel = _shakeTile.Caption = Strings.Tools.DiagTileShake;
        if (_sharpnessTile.Source == null) _sharpnessTile.Placeholder = Strings.Analysis.StateNotExtracted;
        RigidMotionText = _lastRigid is { } rigid
            ? DiagnosticTextFormatter.FormatRigidMotion(rigid.Fit, rigid.Diagonal)
            : Strings.Tools.DiagStatusNotLoaded;
        if (!_hasLoadedFile && !IsBusy) Status = Strings.Tools.DiagStatusNotLoaded;
        Changed?.Invoke();
    }

    private void ClearAll(string status)
    {
        var oldThumbnail = _thumbnail;
        _thumbnail = null;
        _thumbnailTile.Source = null;
        _shakeTile.Background = null;
        oldThumbnail?.Dispose();
        SwapSharpness(null);
        _shakeTile.ShakeField = null;
        _lastRigid = null;
        _hasLoadedFile = false;
        RigidMotionText = Strings.Tools.DiagStatusNotLoaded;
        CrosshairU = null;
        CrosshairV = null;
        Status = status;
        IsBusy = false;
        Changed?.Invoke();
        CrosshairChanged?.Invoke();
    }

    private static void Post(Action action, CancellationToken ct) => UiDispatcher.Post(() =>
    {
        if (ct.IsCancellationRequested) return;
        action();
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        ClearAll(Strings.Tools.DiagStatusNotLoaded);
    }
}
