using CoreAnimation;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.iOS.Core;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using System.ComponentModel;
using ReactiveUI;
using UIKit;
using UniformTypeIdentifiers;
#if DEBUG || PHOTOVIEWER_BENCHMARK
using PhotoViewer.Benchmark;
#endif


namespace PhotoViewer.iOS.Native;

internal sealed partial class iOSNativeRootViewController : UIViewController
{
    /// <summary>摆好主图区的空态提示、错误详情与导航图（设置入口已由长按上下文菜单承担）。</summary>
    private void LayoutOverlays()
    {
        if (!IsViewLoaded) return;
        var fit = _photo.FitArea;
        if ((double)fit.Width <= 0 || (double)fit.Height <= 0) return;
        double horizontalMargin = MainScreenLayout.FilterMargin;
        double hintWidth = Math.Max(0, Math.Min(DesignTokens.ImageHintMaxWidth, (double)fit.Width - 2 * DesignTokens.ImageHintInset));
        double hintLeft = (double)fit.X + ((double)fit.Width - hintWidth) / 2;
        double titleHeight = DesignTokens.ImageHintTitleLineHeight;
        double detailY = titleHeight + DesignTokens.ImageHintRowGap;
        double detailHeight = _showsStartHint ? DesignTokens.ImageHintDetailLineHeight
            : Math.Min(52, Math.Max(0, (double)fit.Height - detailY));
        double hintHeight = _hintDetail.Hidden ? titleHeight : detailY + detailHeight;
        double hintTop = (double)fit.Y + ((double)fit.Height - hintHeight) / 2;
        _hintLabel.Frame = new CGRect(hintLeft, hintTop, hintWidth, titleHeight);
        _hintDetail.Frame = new CGRect(hintLeft, hintTop + detailY, hintWidth, detailHeight);
        _enhanceBusy.Frame = new CGRect(
            (double)fit.X + Math.Max(0, ((double)fit.Width - DesignTokens.ImageBusyWidth) / 2),
            (double)fit.Y + Math.Max(0, (double)fit.Height - DesignTokens.ImageBusyHeight - DesignTokens.ImageBusyBottomOffset),
            DesignTokens.ImageBusyWidth, DesignTokens.ImageBusyHeight);
        // STATE-03：限宽水平居中；药丸可见时整体上移到药丸上方。
        // STATE-05：文件夹不可用状态叠在最下方，提示条再上移到状态条之上。
        double toastLimit = Math.Max(1, Math.Min(DesignTokens.StatusToastMaxWidth, (double)fit.Width - horizontalMargin * 2));
        var toastSize = _toast.Measure(toastLimit);
        double baseBottom = _enhanceBusy.Hidden
            ? DesignTokens.StatusToastBottomMargin
            : DesignTokens.ImageBusyBottomOffset + DesignTokens.ImageBusyHeight + DesignTokens.StatusToastStackGap;
        var folderSize = _folderUnavailable.Measure(toastLimit);
        _folderUnavailable.Frame = new CGRect(
            (double)fit.X + Math.Max(0, ((double)fit.Width - folderSize.Width) / 2),
            (double)fit.Y + Math.Max(0, (double)fit.Height - folderSize.Height - baseBottom),
            folderSize.Width,
            folderSize.Height);
        double toastBottom = baseBottom
            + (_folderUnavailable.Hidden ? 0 : folderSize.Height + DesignTokens.StatusToastStackGap);
        _toast.Frame = new CGRect((double)fit.X + Math.Max(0, ((double)fit.Width - toastSize.Width) / 2),
            (double)fit.Y + Math.Max(0, (double)fit.Height - toastSize.Height - toastBottom),
            toastSize.Width, toastSize.Height);
        UpdateNavigationIndicator();
    }

    /// <summary>
    /// 导航图（与 Mac 同语义）：非适应态且设置开启时显示在主图区右下角，避开安全区与控制栏/分析栏；
    /// 小图只在展示图引用变化（切图/换档/增强）时用 GPU 小目标渲染重出，可见框与百分比每个视口回调都更新。
    /// </summary>
    /// <remarks>
    /// 指示器逐帧跟随缩放与平移，更新时机几乎总是落在 <see cref="UIScrollView"/> 的
    /// ZoomToRect / SetZoomScale 动画（以及宿主外层 UIView 动画块）里，UIKit 会把这几处
    /// Frame / Hidden / 文本改写当作隐式动画：首次出现从 (0,0) 飞向角落、白框换位置时缓慢位移、
    /// 百分比淡入淡出。它只是同步指示器，不做过渡：CATransaction 关闭本子树图层的隐式动作，
    /// <see cref="UIView.PerformWithoutAnimation"/> 再压住 UIView 级的 frame/hidden 补间，
    /// 并先写好几何再显示。只作用于导航图子树，不改 <see cref="UIView.AnimationsEnabled"/>，
    /// 双击 / Fit / 命令的缩放动画仍由滚动视图照常播放。
    /// </remarks>
    internal void UpdateNavigationIndicator()
    {
        if (!IsViewLoaded) return;
        bool show = _main.Settings.ShowZoomIndicator && !_photo.IsFit && _session.Image != null;
        CATransaction.Begin();
        CATransaction.DisableActions = true;
        try
        {
            UIView.PerformWithoutAnimation(() => ApplyNavigationIndicator(show));
        }
        finally
        {
            CATransaction.Commit();
        }
    }

    /// <summary>写入导航图的几何、小图与百分比；调用方已关闭这一子树的动画。</summary>
    /// <param name="show">是否显示（设置开启、非适应态且有照片）。</param>
    private void ApplyNavigationIndicator(bool show)
    {
        if (!show)
        {
            _navigation.Hidden = true;
            return;
        }
        bool compact = _form != ScreenForm.Wide;
        _photo.NavigationLongEdge = iOSNavigationIndicator.LongEdgeFor(compact);
        var size = _photo.NavigationSize;
        var rectangle = _photo.NavigationViewport;
        // 导航图贴主图适应区右下角：适应区已扣掉栏位与裸按钮，不额外避让安全区。
        _navigation.ApplyLayout(_photo.FitArea, size, rectangle, $"{_photo.PhysicalScale * 100:0.##}%", compact);
        if (!ReferenceEquals(_navigationSource, _session.Image) || _navigationBitmapSize != size)
        {
            using var frame = _photo.CaptureLinearFrame(navigation: true);
            using var srgb = ColorEngine.ToSrgb8(frame);
            var previous = _navigationBitmap;
            _navigationBitmap = iOSSymbols.CreateThumbnail(srgb);
            _navigation.ImageView.Image = _navigationBitmap;
            previous?.Dispose();
            _navigationSource = _session.Image;
            _navigationBitmapSize = size;
        }
        // 几何与小图都就位后再显示：首次出现的宿主已停在右下角，不会从 (0,0) 补间。
        _navigation.Hidden = false;
    }

    /// <summary>
    /// 导航图点按/拖动：放大区白框可单指拖动定位（IMAGE-06）。按下区域内保留抓取偏移，
    /// 按在缩略图其他位置先把框心移到该点；拖动中出现双指或主图进入缩放时立即取消拖动。
    /// </summary>
    /// <param name="recognizer">导航图手势识别器。</param>
    private void OnNavigationPan(UIGestureRecognizer recognizer)
    {
        if (recognizer.State is UIGestureRecognizerState.Cancelled or UIGestureRecognizerState.Failed
            || recognizer.NumberOfTouches > 1 || _photo.ScrollView.Zooming)
        {
            _navDragging = false;
            return;
        }

        var point = recognizer.LocationInView(_navigation.ImageView);
        var navSize = _photo.NavigationSize;
        bool outside = (double)point.X < 0 || (double)point.Y < 0
            || (double)point.X > (double)navSize.Width || (double)point.Y > (double)navSize.Height;
        bool starting = recognizer is UITapGestureRecognizer || recognizer.State == UIGestureRecognizerState.Began;
        if (outside && starting)
        {
            _navDragging = false;
            return;
        }

        var rect = _photo.NavigationViewport;
        var visualRect = iOSNavigationIndicator.ComputeVisualViewportRect(rect, navSize, _form != ScreenForm.Wide);

        if (recognizer is UITapGestureRecognizer)
        {
            // 点按：落在放大区外时把框心移到该点；落在放大区内保持原位置。
            bool tapInside = visualRect.Contains(point);
            if (!tapInside)
            {
                _navGrabOffsetX = 0;
                _navGrabOffsetY = 0;
                CenterNavigatorAt(point);
            }

            _navDragging = false;
            return;
        }

        if (recognizer.State == UIGestureRecognizerState.Began)
        {
            bool inside = visualRect.Contains(point);
            _navGrabOffsetX = inside ? (double)point.X - ((double)rect.X + (double)rect.Width / 2) : 0;
            _navGrabOffsetY = inside ? (double)point.Y - ((double)rect.Y + (double)rect.Height / 2) : 0;
            _navDragging = true;
            if (!inside)
            {
                CenterNavigatorAt(point);
            }

            return;
        }

        if ((recognizer.State is UIGestureRecognizerState.Changed or UIGestureRecognizerState.Ended) && _navDragging)
        {
            CenterNavigatorAt(point);
        }

        if (recognizer.State is UIGestureRecognizerState.Ended)
        {
            _navDragging = false;
        }
    }

    /// <summary>把放大区域拖到触点位置，并把框心换算成归一化图像点。</summary>
    /// <param name="point">导航图内的触点。</param>
    private void CenterNavigatorAt(CGPoint point)
    {
        var size = _photo.NavigationSize;
        var rect = _photo.NavigationViewport;
        if ((double)size.Width <= 0 || (double)size.Height <= 0 || (double)rect.Width <= 0 || (double)rect.Height <= 0)
        {
            return;
        }

        double centerX = (double)point.X - _navGrabOffsetX;
        double centerY = (double)point.Y - _navGrabOffsetY;
        double left = Math.Clamp(centerX - (double)rect.Width / 2, 0, Math.Max(0, (double)size.Width - (double)rect.Width));
        double top = Math.Clamp(centerY - (double)rect.Height / 2, 0, Math.Max(0, (double)size.Height - (double)rect.Height));
        _photo.CenterOnNormalizedPoint(
            (left + (double)rect.Width / 2) / (double)size.Width,
            (top + (double)rect.Height / 2) / (double)size.Height);
    }
    /// <summary>星级写回事件：每次提交在真正落盘前触发（验收按此计数写回次数）。</summary>
    internal event Action<ImageFile, int>? RatingCommitted;

    /// <summary>一次接线：两个星级控件共用写回入口、弹窗入口与同一个弹窗实例。</summary>
    private void WireRatingControls()
    {
        foreach (var control in new[] { _phoneRating, _controlBar.RatingControl })
        {
            control.CommitRequested = OnControlCommit;
            control.PopupRequested = () => OpenControlPopup(control);
            control.Popup = _ratingPopup;
        }
    }

    /// <summary>控件入口的写回（展开态点星、紧凑态弹窗提交、读屏增减共用一个入口）。</summary>
    /// <param name="value">星级。</param>
    private void OnControlCommit(int value)
    {
        if (_main.CurrentFile is not { } file) return;
        _ = RateAsync(file, value);
    }

    /// <summary>星级弹窗的写回入口：整组写入来源，成功后由来源 VM 收起并刷新控件。</summary>
    /// <param name="file">目标照片。</param>
    /// <param name="value">星级。</param>
    private async Task CommitPopupAsync(ImageFile file, int value)
    {
        RatingCommitted?.Invoke(file, value);
        if (_main.RatingSources.IsOpen && ReferenceEquals(_main.RatingSources.Target, file))
            await _main.RatingSources.SetRatingAsync(value);
        else
            await _main.SetRatingAsync(file, value);
        UpdateRatingControls();
    }

    /// <summary>把当前照片的评分真值同步到两个星级控件（只刷新显示值，不重建控制栏）。</summary>
    private void UpdateRatingControls()
    {
        var file = _main.CurrentFile;
        int value = Math.Max(0, file?.Rating ?? 0);
        bool conflict = file?.HasRatingConflict ?? false;
        bool enabled = file != null && !_main.FolderVM.IsFolderUnavailable;
        _controlBar.RatingControl.SetState(value, conflict, enabled);
        if (_phoneRating != null) _phoneRating.SetState(value, conflict, enabled);
    }

    /// <summary>控件入口：按形态取展开方向，锚点取控件胶囊（与入口复检用同一矩形）。</summary>
    /// <param name="control">发起入口的星级控件。</param>
    /// <returns>是否打开了弹窗。</returns>
    private bool OpenControlPopup(iOSRatingControl control)
    {
        if (_main.FolderVM.IsFolderUnavailable) return false;
        if (_main.CurrentFile is not { } file) return false;
        var direction = RatingControlGeometry.PopupDirection(_form, _main.IsRowLayout, _notchOnLeft,
            RatingPopupAnchor.Control);
        _ratingPopup.Open(file, control.Capsule, RatingPopupAnchor.Control, direction, horizontalRow: control.Horizontal,
            focusTarget: control);
        return true;
    }

    /// <summary>卡片冲突三角入口：锚点为整张卡片，星排横排，关闭后焦点回到卡片的整卡选择按钮。</summary>
    /// <param name="file">目标照片。</param>
    /// <param name="anchor">卡片视图。</param>
    private void OpenCardPopup(ImageFile file, UIView anchor)
    {
        if (_main.FolderVM.IsFolderUnavailable) return;
        _shakePopup?.Close();
        var direction = RatingControlGeometry.PopupDirection(_form, _main.IsRowLayout, _notchOnLeft, RatingPopupAnchor.Card);
        _ratingPopup.Open(file, anchor, RatingPopupAnchor.Card, direction, horizontalRow: true,
            focusTarget: anchor is iOSThumbnailCard card ? card.SelectButton : anchor);
    }

    /// <summary>FILM-05：卡片抖动图标点击入口——只弹抖动判定浮层，不切换主图。</summary>
    private void OpenShakePopup(ImageFile file, UIView anchor)
    {
        if (_main.FolderVM.IsFolderUnavailable || file.IsShake != true) return;
        _ratingPopup.Close();
        var direction = RatingControlGeometry.PopupDirection(_form, _main.IsRowLayout, _notchOnLeft, RatingPopupAnchor.Card);
        _shakePopup.Toggle(file, anchor, direction);
    }

    /// <summary>卡片入口所在列表滚动：只关闭卡片锚定的弹窗。</summary>
    private void CloseCardPopup()
    {
        _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);
        _shakePopup?.Close();
    }

    /// <summary>
    /// 卡片长按（两档共用）：起手打开该卡片的星级弹窗并把同一次触摸延续到弹窗星排上，
    /// 之后的移动、抬手与取消一一转发——抬手提交后由共享真值驱动收起，点按则保持弹窗。
    /// </summary>
    /// <param name="card">发起长按的卡片（弹窗锚点）。</param>
    /// <param name="state">手势状态。</param>
    /// <param name="point">卡片坐标中的触点。</param>
    private void OnCardLongPress(iOSThumbnailCard card, UIGestureRecognizerState state, CGPoint point)
    {
        if (card.BoundFile is not { } file) return;
        switch (state)
        {
            case UIGestureRecognizerState.Began:
                OpenCardPopup(file, card);
                _ratingPopup.BeginExternal(card, point);
                break;
            case UIGestureRecognizerState.Changed:
                _ratingPopup.MoveExternal(card, point);
                break;
            case UIGestureRecognizerState.Ended:
                _ratingPopup.EndExternal(card, point);
                break;
            case UIGestureRecognizerState.Cancelled:
            case UIGestureRecognizerState.Failed:
                _ratingPopup.CancelExternal();
                break;
        }
    }

    private sealed class ControlScrollObserver(iOSNativeRootViewController owner) : UIScrollViewDelegate
    {
        public override void Scrolled(UIScrollView scrollView)
        {
            if (!scrollView.Dragging && !scrollView.Decelerating) return;
            var offset = scrollView.ContentOffset;
            if (offset == owner._lastControlScrollOffset) return;
            owner._lastControlScrollOffset = offset;
            // 控制栏滚动后控件入口会移出原位：只关闭控件锚定的弹窗，卡片入口照常。
            owner._ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Control);
        }
    }
    /// <summary>
    /// 评分写回经共享 XMP/全来源事务；成功与失败都不在这里判"内存值是否等于请求值"
    /// （写入后内存按磁盘真值回填，重算筛选也可能改变当前照片）。失败提示统一由
    /// <see cref="OnRatingWriteFailed"/> 订阅共享 <c>RatingWriteFailed</c> 触发。
    /// </summary>
    /// <param name="file">目标照片。</param>
    /// <param name="rating">星级。</param>
    internal async Task RateAsync(ImageFile file, int rating)
    {
        RatingCommitted?.Invoke(file, rating);
        await _main.SetRatingAsync(file, rating);
        UpdateRatingControls();
    }

    /// <summary>
    /// 共享层报告评分写回失败：用 STATE-03 提示条说明对象与原因。
    /// 共享层只对真实失败（RolledBack / Partial / 异常）发事件，Superseded / Canceled 不发，故这里不做额外过滤。
    /// </summary>
    /// <param name="failure">本次失败的结果、对象与原因。</param>
    private void OnRatingWriteFailed(RatingWriteFailure failure)
        => UiDispatcher.Post(() => ShowToast(StatusMessages.RatingWriteFailed(
            failure.File.Name, failure.Reason, failure.IsPartial)));

    /// <summary>
    /// 显示 STATE-03 提示条（评分/Full 升级/内存提示共用）：新提示替换旧提示并重置自动消失计时。
    /// </summary>
    /// <param name="message">提示文本。</param>
    internal void ShowToast(string message)
    {
        if (!IsViewLoaded || string.IsNullOrWhiteSpace(message)) return;
        _toast.Show(message);
        LayoutOverlays();
    }

    /// <summary>会话的一次性非阻塞提示（内存压力自动关闭增强）。</summary>
    /// <param name="message">提示文本。</param>
    private void OnSessionNotice(string message) => UiDispatcher.Post(() => ShowToast(message));

    /// <summary>STATE-02：共享层上报的打开失败统一用提示条呈现，不弹模态。</summary>
    /// <param name="message">失败提示正文。</param>
    private void OnOpenFailed(string message) => UiDispatcher.Post(() => ShowToast(message));
    /// <summary>卡片星级按钮写回（[FILM-05] 点星不选择父卡片，改星不切主图）。</summary>
    /// <param name="file">目标照片。</param>
    /// <param name="rating">星级。</param>
    private void OnRateRequested(ImageFile file, int rating) => _ = RateAsync(file, rating);

    /// <summary>
    /// 主图区点击：细节预览触控活动绿框时先解除（"点空白清除"）；否则空态时打开文件夹选择器
    /// （与 Mac 空首屏点开文件同义）。
    /// </summary>
    /// <param name="recognizer">点击识别器。</param>
    private void OnPhotoTapped(UITapGestureRecognizer recognizer)
    {
        var point = recognizer.LocationInView(_photoPane);
        // STATE-05：不可用状态条所在区域属于状态提示（含其中的文字按钮），不当作主图点按。
        if (!_folderUnavailable.Hidden && _folderUnavailable.Frame.Contains(point)) return;
        if (_photo.FitArea.Contains(point)) TapPhoto();
    }

    /// <summary>主图点按入口（识别器与验收共用）：解除触控活动绿框优先，其次空态打开文件夹。</summary>
    internal void TapPhoto()
    {
        if (_detailVisible || !_detailHighlight.Hidden)
        {
            _analysisPane.ClearDetailHighlight();
            HideDetailHighlight();
            return;
        }
        if (_main.FolderVM.IsStartScreen && _session.Image == null && !_session.IsLoadingVisible
            && string.IsNullOrWhiteSpace(_session.Error)) _ = OpenFolderPickerAsync();
    }
    /// <summary>
    /// 细节预览高亮：把命中的细节预览中心/对焦框换算成主图上的令牌线宽绿框。
    /// 来自触控板 hover 或手指触控活动（两者都经细节预览的 <c>HighlightChanged</c>）。
    /// </summary>
    /// <param name="visible">是否显示绿框。</param>
    /// <param name="u">裁剪中心归一化横坐标。</param>
    /// <param name="v">裁剪中心归一化纵坐标。</param>
    /// <param name="frameWidth">对焦框归一化宽；null 表示用裁剪区。</param>
    /// <param name="frameHeight">对焦框归一化高。</param>
    private void UpdateDetailHighlight(bool visible, double u, double v, double? frameWidth, double? frameHeight)
    {
        _detailU = u;
        _detailV = v;
        _detailFrameWidth = frameWidth;
        _detailFrameHeight = frameHeight;
        _detailVisible = visible;
        ApplyDetailHighlight();
    }

    /// <summary>按当前视口与细节中心重算绿框（缩放/平移、切图与栏位显隐后都调用）。</summary>
    private void ApplyDetailHighlight()
    {
        if (!_detailVisible || !_main.IsAnalysisViewVisible || _session.Image == null)
        {
            _detailHighlight.Hidden = true;
            return;
        }
        double scale = _photo.PointScale;
        double boxWidth, boxHeight;
        if (_detailFrameWidth is { } width && _detailFrameHeight is { } height)
        {
            boxWidth = width * _photo.DisplayWidth * scale;
            boxHeight = height * _photo.DisplayHeight * scale;
        }
        else
        {
            boxWidth = boxHeight = _analysisPane.CropPixels * scale;
        }
        var center = _photo.ViewPoint(_detailU, _detailV);
        _detailHighlight.Frame = new CGRect(center.X - boxWidth / 2, center.Y - boxHeight / 2, boxWidth, boxHeight);
        _detailHighlight.Hidden = false;
    }

    /// <summary>收起主图绿框（分析栏隐藏、切图或点空白时）。</summary>
    private void HideDetailHighlight()
    {
        _detailVisible = false;
        _detailHighlight.Hidden = true;
    }

    /// <summary>细节预览双击：把主图定位到该归一化点并放大到物理 100%。</summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    private void FocusDetailPoint(double u, double v) => _photo.FocusOnPoint(u, v, 1);
    /// <summary>
    /// IMAGE-03：屏上有代理时 Full 升级失败只给 STATE-03 非阻塞提示，不覆盖"无法打开该图片"；
    /// 同一次失败只提示一次，成功或换文件后重新允许提示。
    /// </summary>
    private void UpdateFullErrorToast()
    {
        if (_session.FullError.Length == 0)
        {
            _lastFullError = string.Empty;
            return;
        }
        if (_session.FullError == _lastFullError) return;
        _lastFullError = _session.FullError;
        ShowToast(_session.FullError);
    }
    /// <summary>同步空态/加载提示与解码失败详情（Full 升级失败走提示条，不占用此处）。</summary>
    private void UpdateHint()
    {
        var (title, detail) = PhotoHintText.Resolve(
            _main.CurrentFile != null, _session.Error, _session.IsLoadingVisible,
            touch: true, showEmpty: _main.FolderVM.IsStartScreen);
        _showsStartHint = title == PhotoHintText.EmptyProductTitle;
        _hintLabel.Text = title;
        _hintLabel.TextColor = _showsStartHint ? iOSColors.FromToken(DesignTokens.ColorTextPrimary) : UIColor.Label;
        _hintDetail.Lines = _showsStartHint ? 1 : 0;
        _hintDetail.TextColor = _showsStartHint ? iOSColors.FromToken(DesignTokens.ColorTextSecondary) : UIColor.SecondaryLabel;
        if (_showsStartHint)
        {
            var parts = PhotoHintText.EmptyDetailParts(touch: true);
            using var text = new NSMutableAttributedString(detail, new UIStringAttributes
            {
                Font = _hintDetail.Font,
                ForegroundColor = _hintDetail.TextColor,
            });
            using var gap = NSNumber.FromDouble(DesignTokens.ImageHintSeparatorGap);
            int separator = parts.Prefix.Length;
            text.AddAttribute(UIStringAttributeKey.KerningAdjustment, gap, new NSRange(separator - 1, 1 + parts.Separator.Length));
            text.AddAttribute(UIStringAttributeKey.ForegroundColor, iOSColors.FromToken(DesignTokens.ColorTextTertiary),
                new NSRange(separator, parts.Separator.Length));
            _hintDetail.AttributedText = text;
        }
        else
        {
            _hintDetail.Text = detail;
        }
        _hintLabel.Hidden = title.Length == 0;
        _hintDetail.Hidden = detail.Length == 0;
    }
    /// <summary>导航图单指拖动委托：允许与主图捏合缩放同时识别，双指介入时让位给主图缩放（IMAGE-06）。</summary>
    private sealed class NavigationGestureDelegate : UIGestureRecognizerDelegate
    {
        public override bool ShouldRecognizeSimultaneously(UIGestureRecognizer gestureRecognizer, UIGestureRecognizer otherGestureRecognizer)
            => otherGestureRecognizer is UIPinchGestureRecognizer;
    }
}

