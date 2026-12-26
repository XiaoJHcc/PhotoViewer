using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.ViewModels.Main;
using UIKit;

namespace PhotoViewer.iOS.Core;

/// <summary>
/// MENU-09@ios：移动端分享执行服务。
/// 原文件优先直接传递可读本地路径，无本地路径时流式复制至应用缓存目录；
/// 「转换 JPG」在后台解码全分辨率并经 ColorEngine 转 sRGB8 编码至缓存目录，再唤起原生 UIActivityViewController。
/// </summary>
internal static class iOSShareService
{
    /// <summary>执行一次分享动作，不阻塞观片主线程。</summary>
    internal static async Task ShareAsync(
        UIViewController presenter,
        UIView? anchorView,
        PhotoShareOption option,
        Action<string> showToast,
        CancellationToken cancellationToken = default)
    {
        string cacheRoot = NSSearchPath.GetDirectories(NSSearchPathDirectory.CachesDirectory, NSSearchPathDomain.User, true)
            .FirstOrDefault() ?? Path.GetTempPath();

        try
        {
            string sharePath;
            if (option.Kind == PhotoShareOptionKind.ConvertToJpg)
            {
                sharePath = await PhotoShareJpegExporter.ExportToJpegAsync(
                    option.File.File, cacheRoot, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else if (option.File.File.TryGetLocalPath() is { Length: > 0 } localPath && System.IO.File.Exists(localPath))
            {
                sharePath = localPath;
            }
            else
            {
                sharePath = await PhotoShareJpegExporter.CopyOriginalToCacheAsync(
                    option.File.File, cacheRoot, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            await UiDispatcher.InvokeAsync(() =>
            {
                if (presenter.View?.Window == null) return;
                var url = NSUrl.FromFilename(sharePath);
                var activity = new UIActivityViewController(new NSObject[] { url }, null);
                if (activity.PopoverPresentationController is { } popover)
                {
                    var source = anchorView is { Window: not null, Hidden: false } ? anchorView : presenter.View;
                    popover.SourceView = source;
                    popover.SourceRect = ReferenceEquals(source, anchorView)
                        ? source.Bounds
                        : new CGRect(source.Bounds.GetMidX(), source.Bounds.GetMidY(), 1, 1);
                }
                var host = presenter.PresentedViewController ?? presenter;
                host.PresentViewController(activity, animated: true, completionHandler: null);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 用户取消或发起新分享，不弹错误提示。
        }
        catch (Exception ex)
        {
            AppLog.For(typeof(iOSShareService)).LogWarning(ex, "分享文件 {FileName} 失败", option.File.File.Name);
            await UiDispatcher.InvokeAsync(() =>
                showToast(StatusMessages.ShareFailed(option.File.File.Name, StatusMessages.ReasonFor(ex)))).ConfigureAwait(false);
        }
    }
}
