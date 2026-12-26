using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using AndroidX.Core.Content;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.ViewModels.Main;

namespace PhotoViewer.Android.Core;

/// <summary>
/// MENU-09@android：移动端分享执行服务。
/// 负责在后台准备原文件缓存副本或转换全分辨率 sRGB JPEG，再经 FileProvider 与系统分享表（ACTION_SEND）唤起分享。
/// </summary>
internal static class AndroidShareService
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidShareService));

    /// <summary>执行一次分享动作；原文件与转换 JPG 均在后台准备，不阻塞观片主线程。</summary>
    internal static async Task ShareAsync(
        Activity activity,
        PhotoShareOption option,
        Action<string> showToast,
        CancellationToken cancellationToken = default)
    {
        string? cacheRoot = activity.CacheDir?.AbsolutePath;
        if (string.IsNullOrWhiteSpace(cacheRoot))
        {
            await UiDispatcher.InvokeAsync(() =>
                showToast(StatusMessages.ShareFailed(option.File.File.Name, Strings.Reason.ShareTempCacheFailed))).ConfigureAwait(false);
            return;
        }

        try
        {
            string sharePath = option.Kind == PhotoShareOptionKind.ConvertToJpg
                ? await PhotoShareJpegExporter.ExportToJpegAsync(option.File.File, cacheRoot, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await PhotoShareJpegExporter.CopyOriginalToCacheAsync(option.File.File, cacheRoot, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            await UiDispatcher.InvokeAsync(() =>
            {
                if (activity.IsFinishing || activity.IsDestroyed) return;
                string authority = $"{activity.PackageName}.fileprovider";
                using var javaFile = new Java.IO.File(sharePath);
                var uri = FileProvider.GetUriForFile(activity, authority, javaFile);
                string mime = PhotoShareJpegExporter.MimeTypeForFileName(sharePath);

                using var send = new Intent(Intent.ActionSend);
                send.SetType(mime);
                send.PutExtra(Intent.ExtraStream, uri);
                send.AddFlags(ActivityFlags.GrantReadUriPermission);
                send.ClipData = ClipData.NewRawUri(Path.GetFileName(sharePath), uri);

                using var chooser = Intent.CreateChooser(send, (string?)null);
                chooser?.AddFlags(ActivityFlags.GrantReadUriPermission);
                activity.StartActivity(chooser ?? send);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 用户切换或取消分享，不弹错误提示。
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "[Share] 分享失败 (file={File}, hr={HResult})", option.File.File.Name, ex.HResult);
            await UiDispatcher.InvokeAsync(() =>
            {
                if (!activity.IsFinishing && !activity.IsDestroyed)
                    showToast(StatusMessages.ShareFailed(option.File.File.Name, StatusMessages.ReasonFor(ex)));
            }).ConfigureAwait(false);
        }
    }
}
