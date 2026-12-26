using System;
using System.Collections.Generic;
using System.ComponentModel;
using Android.Content.Res;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.Button;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Library;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;

namespace PhotoViewer.Android.Native;

/// <summary>
/// Android 相似聚类面板：复用胶片栏卡片与单轴几何，第二行显示相似度百分比 + 从
/// <c>sim.score.lowerBound</c> 起的柱状条；
/// 三态（列表 / 未提取 / 无相似）与动作区读共享 <see cref="SimilarityPanelViewModel"/>。
/// 行布局从胶片栏右侧切出一列，列布局接在文件栏下方；点击卡片走共享 `SelectItemCommand`（保留锚点）。
/// </summary>
internal sealed class AndroidSimilarityPanel : LinearLayout
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidSimilarityPanel));

    private readonly MainViewModel _main;
    private readonly SimilarityPanelViewModel _panel;
    private readonly RecyclerView _list;
    private readonly SimilarityAdapter _adapter;
    private readonly LinearLayout _footer;
    private readonly LinearLayout _footerRow;
    private readonly TextView _footerError;
    private readonly TextView _empty;
    private readonly TextView _error;
    private readonly TextView _status;
    private readonly MaterialButton _actionSlot;
    private readonly MaterialButton _emptyActionSlot;
    private readonly LinearLayout _emptyHost;
    private bool _horizontal = true;
    private bool _disposed;

    /// <summary>行布局交叉轴高度（列表与空态/动作区同高，取共享几何）。</summary>
    internal double CrossSize => _horizontal ? SimilarityPanelGeometry.ListCross : SimilarityPanelGeometry.PanelWidth;
    /// <summary>当前是否横向列表。</summary>
    internal bool Horizontal => _horizontal;
    /// <summary>列表是否可见（与空态互斥）。</summary>
    internal bool IsListVisible => _list.Visibility == ViewStates.Visible;
    /// <summary>当前列表项数量。</summary>
    internal int ItemCount => _panel.SimilarItems.Count;
    /// <summary>列表态停靠区错误文案（验收用）。</summary>
    internal string? DockErrorTextForChecks => _footerError.Text;
    /// <summary>列表态停靠区错误标签是否可见（验收用）。</summary>
    internal bool DockErrorVisibleForChecks => _footerError.Visibility == ViewStates.Visible;

    /// <summary>卡片星级弹窗入口：冲突三角与长按都打开同一个星级弹窗（定位与收起由主屏统一负责）。</summary>
    internal ICardRatingPopupHost? PopupHost { get; set; }

    /// <summary>构建面板视图树并订阅共享 VM。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="main">共享主 VM。</param>
    public AndroidSimilarityPanel(Context context, MainViewModel main) : base(context)
    {
        _main = main;
        _panel = main.FileVM.SimilarityPanel;
        Orientation = global::Android.Widget.Orientation.Vertical;
        var border = new global::Android.Graphics.Drawables.GradientDrawable();
        border.SetColor(AndroidUiTheme.SimPanelBackground);
        border.SetStroke((int)Math.Max(1, AndroidUiTheme.Dp(context, DesignTokens.SimPanelBorderWidth)),
            AndroidUiTheme.SimPanelBorder);
        border.SetCornerRadius((float)AndroidUiTheme.Dp(context, DesignTokens.SimPanelCornerRadius));
        Background = border;
        SetClipToPadding(false);

        _list = new RecyclerView(context) { OverScrollMode = OverScrollMode.Never };
        _list.SetBackgroundColor(Color.Transparent);
        _list.SetPadding(0, 0, 0, 0);
        _adapter = new SimilarityAdapter(this);
        _list.SetAdapter(_adapter);
        _list.AddItemDecoration(new SimilarityGapDecoration(this));
        _list.SetLayoutManager(new LinearLayoutManager(context, LinearLayoutManager.Horizontal, false));
        _list.SetItemAnimator(null);
        AddView(_list, new LayoutParams(LayoutParams.MatchParent, 0) { Weight = 1 });

        _footer = new LinearLayout(context) { Orientation = global::Android.Widget.Orientation.Vertical };
        _footer.SetGravity(GravityFlags.CenterHorizontal);
        // SIM-10：列表态动作区同样承载提取错误，不只在空态显示。
        _footerError = Text("", DesignTokens.SimDockFontSize, AndroidUiTheme.SimError);
        _footerError.Gravity = GravityFlags.Center;
        _footerError.SetMaxWidth(AndroidUiTheme.DpPx(this, DesignTokens.SimErrorMaxWidth));
        _footerError.Visibility = ViewStates.Gone;
        _status = Text("", DesignTokens.SimDockFontSize, AndroidUiTheme.SimCaption);
        _actionSlot = ActionButton(Strings.Similarity.ActionExtractAll, () =>
        {
            Logger.LogInformation("[Native] 相似聚类：开始提取全部 (emptyState={EmptyState})", false);
            _panel.StartIndexingCommand();
        });
        _footerRow = new LinearLayout(context);
        ArrangeFooter(true);
        _footer.AddView(_footerError, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        _footer.AddView(_footerRow, new LayoutParams(LayoutParams.MatchParent,
            AndroidUiTheme.DpPx(this, DesignTokens.SimActionHeightAndroid)));
        _footer.Visibility = ViewStates.Gone;

        _emptyHost = new LinearLayout(context) { Orientation = global::Android.Widget.Orientation.Vertical };
        _emptyHost.SetGravity(GravityFlags.Center);
        int emptyMargin = AndroidUiTheme.DpPx(this, DesignTokens.SimEmptyMargin);
        _emptyHost.SetPadding(emptyMargin, emptyMargin, emptyMargin, emptyMargin);
        _empty = Text(Strings.Similarity.EmptyNone, DesignTokens.SimEmptyFontSize, AndroidUiTheme.SimPlaceholder);
        _empty.Gravity = GravityFlags.Center;
        _error = Text("", DesignTokens.SimDockFontSize, AndroidUiTheme.SimError);
        _error.Gravity = GravityFlags.Center;
        _emptyActionSlot = ActionButton(Strings.Similarity.ActionExtractAll, () =>
        {
            Logger.LogInformation("[Native] 相似聚类：开始提取全部 (emptyState={EmptyState})", true);
            _panel.StartIndexingCommand();
        });
        int spacing = AndroidUiTheme.DpPx(this, DesignTokens.SimEmptySpacing);
        _emptyHost.AddView(_empty, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent)
        {
            BottomMargin = spacing,
        });
        _emptyHost.AddView(_error, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent)
        {
            BottomMargin = spacing,
        });
        _emptyHost.AddView(_emptyActionSlot, new LayoutParams(
            AndroidUiTheme.DpPx(this, DesignTokens.SimActionWidth),
            AndroidUiTheme.DpPx(this, DesignTokens.SimActionHeightAndroid))
        {
            Gravity = GravityFlags.CenterHorizontal,
        });
        AddView(_emptyHost, new LayoutParams(LayoutParams.MatchParent, 0) { Weight = 1 });
        AddView(_footer, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        _panel.PropertyChanged += OnPanelChanged;
        _main.Settings.PropertyChanged += OnSettingsChanged;
        Refresh();
    }

    /// <summary>设置列表方向（行布局横向、列布局纵向）并重载。</summary>
    /// <param name="horizontal">是否横向。</param>
    internal void SetLayout(bool horizontal)
    {
        _horizontal = horizontal;
        _list.SetLayoutManager(new LinearLayoutManager(Context,
            horizontal ? LinearLayoutManager.Horizontal : LinearLayoutManager.Vertical, false));
        // 行布局面板较宽，计数与按钮同排；列布局面板较窄，计数放在按钮上方。
        ArrangeFooter(horizontal);
        _adapter.NotifyDataSetChanged();
    }

    /// <summary>按面板方向重排行布局停靠区：横排为「计数 + 按钮」，竖排为「计数 / 按钮」。</summary>
    /// <param name="horizontal">是否行布局。</param>
    private void ArrangeFooter(bool horizontal)
    {
        _footerRow.Orientation = horizontal ? global::Android.Widget.Orientation.Horizontal : global::Android.Widget.Orientation.Vertical;
        _footerRow.SetGravity(horizontal ? GravityFlags.CenterVertical : GravityFlags.CenterHorizontal);
        _footerRow.RemoveAllViews();
        if (horizontal)
        {
            _footerRow.AddView(_status, new LayoutParams(0, LayoutParams.MatchParent) { Weight = 1 });
            _footerRow.AddView(_actionSlot, new LayoutParams(
                AndroidUiTheme.DpPx(this, DesignTokens.SimActionWidth),
                AndroidUiTheme.DpPx(this, DesignTokens.SimActionHeightAndroid)));
        }
        else
        {
            _footerRow.AddView(_status, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
            _footerRow.AddView(_actionSlot, new LayoutParams(
                AndroidUiTheme.DpPx(this, DesignTokens.SimActionWidth),
                AndroidUiTheme.DpPx(this, DesignTokens.SimActionHeightAndroid))
            {
                Gravity = GravityFlags.CenterHorizontal,
                TopMargin = AndroidUiTheme.DpPx(this, DesignTokens.SimDockSpacing),
            });
        }
    }

    /// <summary>可见卡片重绘：后台星级/来源补齐后重读 <see cref="ImageFile.Rating"/> 与冲突态。</summary>
    internal void RefreshCardStates()
    {
        for (int index = 0; index < _list.ChildCount; index++)
            if (_list.GetChildAt(index) is AndroidThumbnailCard card) card.Invalidate();
    }

    /// <summary>同步共享 VM 到列表/三态/动作区。</summary>
    internal void Refresh()
    {
        bool hasItems = _panel.HasItems;
        _list.Visibility = hasItems ? ViewStates.Visible : ViewStates.Gone;
        _emptyHost.Visibility = hasItems ? ViewStates.Gone : ViewStates.Visible;
        _empty.Text = _panel.ShowFullPlaceholder
            ? Strings.Similarity.EmptyNone
            : Strings.Similarity.EmptyNotExtracted;
        _error.Text = _panel.IndexError ?? "";
        _error.Visibility = _panel.HasIndexError ? ViewStates.Visible : ViewStates.Gone;
        bool listState = hasItems;
        _footer.Visibility = listState && _panel.ShowActionArea ? ViewStates.Visible : ViewStates.Gone;
        _footerError.Text = _panel.IndexError ?? "";
        _footerError.Visibility = listState && _panel.ShowActionAreaError ? ViewStates.Visible : ViewStates.Gone;
        _actionSlot.Visibility = listState && _panel.ShowActionButton ? ViewStates.Visible : ViewStates.Gone;
        _actionSlot.Text = _panel.HasItems ? Strings.Similarity.ActionFillAll : Strings.Similarity.ActionExtractAll;
        _emptyActionSlot.Visibility = !listState && _panel.ShowActionButton ? ViewStates.Visible : ViewStates.Gone;
        _emptyActionSlot.Text = _panel.HasItems ? Strings.Similarity.ActionFillAll : Strings.Similarity.ActionExtractAll;
        // SIM-03：文本进度保留，提取中用进度色，未提取计数用说明色。
        _status.SetTextColor(_panel.IsStateIndexing ? AndroidUiTheme.SimProgress : AndroidUiTheme.SimCaption);
        _status.Text = _panel.IsStateIndexing
            ? (_panel.IsIndexTotalUnknown
                ? Strings.Similarity.Extracting
                : Strings.Similarity.Progress(_panel.IndexProgress, _panel.IndexTotal))
            : (_panel.HasUnindexed ? Strings.Similarity.CaptionUnextracted(_panel.UnindexedCount) : "");
        if (!listState && _panel.IsStateIndexing)
            _empty.Text = _panel.IsIndexTotalUnknown
                ? Strings.Similarity.Extracting
                : Strings.Similarity.ExtractingProgress(_panel.IndexProgress, _panel.IndexTotal);
        else if (!listState)
            _empty.Text = _panel.ShowFullPlaceholder
                ? Strings.Similarity.EmptyNone
                : Strings.Similarity.EmptyNotExtracted;
        _adapter.NotifyDataSetChanged();
        RequestLayout();
    }

    /// <summary>
    /// 行布局列表态停靠区的自然宽度（SIM-07）：动作按钮、未提取计数与错误文本较宽者加左右外边距。
    /// 主窗口用它给共享 <see cref="SimilarityPanelGeometry.RowWidth"/> 预留停靠区，否则 1–2 项列表会被动作区挤成零宽。
    /// </summary>
    /// <returns>停靠区宽度（dp）；面板未显示动作区时仍返回自然宽，由调用方按状态决定是否计入。</returns>
    internal double DockMeasureWidth()
    {
        double text = MeasureTextWidthDp(_status);
        double error = _footerError.Visibility == ViewStates.Visible
            ? Math.Min(DesignTokens.SimErrorMaxWidth, MeasureTextWidthDp(_footerError))
            : 0;
        return SimilarityPanelGeometry.DockWidth(Math.Max(text, error));
    }

    /// <summary>文本控件的自然宽度（dp，不换行）。</summary>
    /// <param name="view">文本控件。</param>
    /// <returns>自然宽度（dp）。</returns>
    private double MeasureTextWidthDp(TextView view)
    {
        string text = view.Text ?? "";
        if (text.Length == 0) return 0;
        var paint = view.Paint;
        return paint == null ? 0 : paint.MeasureText(text) / AndroidUiTheme.Density(Context!);
    }

    private void OnPanelChanged(object? sender, PropertyChangedEventArgs args) => Post(Refresh);

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PhotoViewer.ViewModels.Settings.SettingsViewModel.ShowRating)) Post(Refresh);
    }

    /// <summary>以当前面板宽度/高度重排列表内边距（行布局横向、列布局纵向）。</summary>
    /// <param name="changed">尺寸变化标记。</param>
    /// <param name="l">左。</param>
    /// <param name="t">上。</param>
    /// <param name="r">右。</param>
    /// <param name="b">下。</param>
    protected override void OnLayout(bool changed, int l, int t, int r, int b)
    {
        base.OnLayout(changed, l, t, r, b);
        int padding = AndroidUiTheme.DpPx(this, SimilarityPanelGeometry.ListPadding / 2);
        _list.SetPadding(padding, padding, padding, padding);
    }

    private TextView Text(string text, double size, Color color)
    {
        var view = new TextView(Context)
        {
            Text = text,
            TextSize = (float)size,
        };
        view.SetTextColor(color);
        view.Gravity = GravityFlags.Center;
        return view;
    }

    /// <summary>
    /// 相似面板动作按钮（SIM-03）：Material 文本动作，底色、描边、圆角与文字取 <c>color.sim.action.*</c> /
    /// <c>sim.action.*</c> 令牌，点按区取 <c>sim.action.width</c> 与 <c>sim.action.height@android</c>。
    /// </summary>
    /// <param name="text">按钮文案。</param>
    /// <param name="action">点击动作。</param>
    /// <returns>按钮。</returns>
    private MaterialButton ActionButton(string text, Action action)
    {
        var button = new MaterialButton(Context!)
        {
            Text = text,
        };
        button.SetTextSize(global::Android.Util.ComplexUnitType.Sp, (float)DesignTokens.SimActionFontSize);
        button.SetAllCaps(false);
        button.SetIncludeFontPadding(false);
        button.SetTextColor(AndroidUiTheme.SimActionForeground);
        button.SetPadding(0, 0, 0, 0);
        button.InsetTop = 0;
        button.InsetBottom = 0;
        button.InsetLeft = 0;
        button.InsetRight = 0;
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        button.SetMinimumHeight(0);
        button.CornerRadius = AndroidUiTheme.DpPx(this, DesignTokens.SimActionCornerRadius);
        button.BackgroundTintList = ColorStateList.ValueOf(AndroidUiTheme.SimActionBackground);
        // 与主屏命令按钮同一状态层色板。
        button.RippleColor = AndroidX.Core.Content.ContextCompat.GetColorStateList(Context!, Resource.Color.pv_glass_state_layer);
        button.StrokeWidth = Math.Max(1, AndroidUiTheme.DpPx(this, DesignTokens.SimPanelBorderWidth));
        button.StrokeColor = ColorStateList.ValueOf(AndroidUiTheme.SimActionBorder);
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>相似项适配器：复用胶片栏卡片，第二行换成百分比 + 柱状条。</summary>
    private sealed class SimilarityAdapter : RecyclerView.Adapter
    {
        private readonly AndroidSimilarityPanel _owner;

        public SimilarityAdapter(AndroidSimilarityPanel owner) => _owner = owner;

        public override int ItemCount => _owner._panel.SimilarItems.Count;

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var card = new AndroidThumbnailCard(parent.Context!);
            var density = AndroidUiTheme.Density(parent.Context!);
            card.LayoutParameters = new RecyclerView.LayoutParams(
                (int)Math.Round(AndroidThumbnailCard.CardWidthDp * density),
                (int)Math.Round(AndroidThumbnailCard.CardHeightDp * density));
            return new CardHolder(card);
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is not CardHolder cardHolder) return;
            var items = _owner._panel.SimilarItems;
            if (position < 0 || position >= items.Count) return;
            var item = items[position];
            double lowerBound = DesignTokens.SimScoreLowerBound;
            double progress = Math.Clamp((item.Score - lowerBound) / (1 - lowerBound), 0, 1);
            cardHolder.Card.Bind(item.File, _owner._main.Settings.ShowRating,
                selected => _owner._panel.SelectItemCommand(item),
                (selected, rating) => { if (_owner._main.CurrentFile != null) _ = _owner._main.SetRatingAsync(selected, rating); },
                secondLineText: $"{item.Score * 100:0}%", secondLineProgress: progress, selectByDisplayedImage: true,
                popupHost: _owner.PopupHost);
            _owner._main.FileVM.ThumbnailList.QueueThumbnailLoad(item.File, true);
        }
    }

    /// <summary>相似卡片之间的显式间距：与主胶片大档同值（6），只在后一项前导侧补一份。</summary>
    private sealed class SimilarityGapDecoration : RecyclerView.ItemDecoration
    {
        private readonly AndroidSimilarityPanel _owner;

        /// <summary>绑定宿主，间距随当前列表方向读取。</summary>
        /// <param name="owner">相似面板。</param>
        public SimilarityGapDecoration(AndroidSimilarityPanel owner) => _owner = owner;

        /// <summary>为第 2 张起的卡片在主轴上留出显式间距。</summary>
        /// <param name="outRect">输出偏移。</param>
        /// <param name="view">卡片视图。</param>
        /// <param name="parent">列表。</param>
        /// <param name="state">布局状态。</param>
        public override void GetItemOffsets(Rect outRect, View view, RecyclerView parent, RecyclerView.State state)
        {
            outRect.Set(0, 0, 0, 0);
            if (parent.GetChildAdapterPosition(view) <= 0) return;
            int gap = (int)Math.Round(FilmCardGeometry.Spacing(FilmCardTier.Large) * AndroidUiTheme.Density(parent.Context!));
            if (_owner._horizontal) outRect.Left = gap;
            else outRect.Top = gap;
        }
    }

    /// <summary>卡片 ViewHolder。</summary>
    private sealed class CardHolder : RecyclerView.ViewHolder
    {
        internal AndroidThumbnailCard Card { get; }
        public CardHolder(AndroidThumbnailCard view) : base(view) => Card = view;
    }

    /// <summary>释放订阅。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _panel.PropertyChanged -= OnPanelChanged;
            _main.Settings.PropertyChanged -= OnSettingsChanged;
            _adapter.Dispose();
        }
        base.Dispose(disposing);
    }
}
