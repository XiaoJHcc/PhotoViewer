using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Library;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 分析栏只读门面:从 <see cref="ImageFile"/> 出发计算指纹,AI 版并行读 photo_patches + photos.cv_grid,
/// 标准版只读 photos.cv_grid;返回反序列化后的 patch token（AI）与 <see cref="CvGridResult"/>(含 CV 实际解码尺寸)。
///
/// 抽自诊断页的只读缓存读取路径,差别在于:
/// 仅做读库,不触发任何解码 / ONNX 推理 / CV 重算 — 缺失即为缺失,由调用方决定如何呈现(显示"未提取"占位)。
///
/// 切分两步:<see cref="ComputeFingerprintAsync"/> 同步算指纹给 <see cref="AnalysisResultCache"/> 命中检查用,
/// <see cref="ReadByFingerprintAsync"/> 给 cache miss 时的实际读库路径用。
/// </summary>
public static class AnalysisDataReader
{
    private static readonly ILogger Log = AppLog.For(typeof(AnalysisDataReader));

    /// <summary>
    /// 已成功读到的部分缓存。任一字段可能为 null,代表对应数据不在库或 schema 不匹配。
    /// </summary>
    public sealed class Result
    {
        /// <summary>DINO patch token(1024 × 384 floats),null 表示未入库。</summary>
        public float[]? Patches { get; init; }

        /// <summary>CV v5 七标量结果,null 表示未入库或版本不匹配。</summary>
        public CvGridResult? Cv { get; init; }

        /// <summary>显示方向的分析图宽度(像素)；读库取已存 CV 尺寸，现算无 CV 时仍可用于诊断比例。</summary>
        public int CvImageWidth { get; init; }

        /// <summary>显示方向的分析图高度(像素)；读库取已存 CV 尺寸，现算无 CV 时仍可用于诊断比例。</summary>
        public int CvImageHeight { get; init; }

        /// <summary>所有数据都缺失。</summary>
        public bool IsEmpty => Patches == null && Cv == null;
    }

    /// <summary>
    /// 计算指纹:依赖 EXIF + 修改时间;无法取到稳定时间戳时返回 null。
    /// 与 <see cref="DinoFeatureCache"/> 内部使用的指纹算法一致(同次曝光的 RAW/HEIF/JPG 共享指纹)。
    /// </summary>
    public static async Task<string?> ComputeFingerprintAsync(ImageFile file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var exif = await file.LoadExifDataAsync().ConfigureAwait(false);
        if (!file.ModifiedDate.HasValue)
            await file.LoadBasicPropertiesAsync().ConfigureAwait(false);

        var input = ExifFingerprintFactory.BuildInput(file.Name, exif, file.ModifiedDate?.UtcDateTime);
        return input is null ? null : PhotoFingerprint.Compute(input);
    }

    /// <summary>
    /// 给定指纹,并行读 photo_patches + photos.cv_grid 并反序列化。
    /// </summary>
    public static async Task<Result> ReadByFingerprintAsync(string fingerprint, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            float[]? patches = null;
#if PHOTOVIEWER_DINO
            var patchTask = PhotoDatabase.ReadPatchesAsync(fingerprint, DinoModelResources.ModelId);
            var cvTask = PhotoDatabase.ReadCvGridAsync(fingerprint);
            await Task.WhenAll(patchTask, cvTask).ConfigureAwait(false);
            if (patchTask.Result is byte[] pBlob)
            {
                int total = DinoModelResources.PatchTokenCount * DinoModelResources.FeatureDim;
                if (pBlob.Length == total * sizeof(float))
                {
                    patches = new float[total];
                    for (int i = 0; i < total; i++)
                        patches[i] = BinaryPrimitives.ReadSingleLittleEndian(pBlob.AsSpan(i * sizeof(float), sizeof(float)));
                }
            }
            var cvRecord = cvTask.Result;
#else
            var cvRecord = await PhotoDatabase.ReadCvGridAsync(fingerprint).ConfigureAwait(false);
#endif
            CvGridResult? cv = null;
            int cvW = 0, cvH = 0;
            if (cvRecord is { Blob: var cvBlob, Spec: var cvSpec, ImageWidth: var w, ImageHeight: var h }
                && cvSpec == CvGridResult.CurrentVersion)
            {
                cv = CvGridResult.Decode(cvBlob, cvSpec);
                if (cv != null)
                {
                    cvW = w;
                    cvH = h;
                }
            }

            return new Result { Patches = patches, Cv = cv, CvImageWidth = cvW, CvImageHeight = cvH };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[AnalysisDataReader] read failed for {Fingerprint}", fingerprint);
            return new Result();
        }
    }

    /// <summary>
    /// 两步合一:计算指纹 → 读库。指纹失败时返回空 <see cref="Result"/>。供仅需读一次的旧路径使用。
    /// </summary>
    public static async Task<Result> TryReadAsync(ImageFile file, CancellationToken ct)
    {
        var fp = await ComputeFingerprintAsync(file, ct).ConfigureAwait(false);
        if (fp == null) return new Result();
        return await ReadByFingerprintAsync(fp, ct).ConfigureAwait(false);
    }
}
