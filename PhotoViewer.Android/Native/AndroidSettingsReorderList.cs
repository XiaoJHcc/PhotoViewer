using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.CheckBox;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 设置页可勾选可排序表（SETTINGS-15）：RecyclerView + ItemTouchHelper 拖拽，
/// 行尾把手是拖动载体；把手轻点打开「上移/下移」菜单，作为不拖拽的等价入口（SETTINGS-13）。
/// 表自身不滚动，高度由行数决定，滚动交给设置页。SETTINGS-17 的「上一张/下一张」也用本表承载，
/// 但它是只有一行的独立卡片、不显示把手，排序只发生在完整命令表内。
/// </summary>
internal sealed class AndroidSettingsReorderList : RecyclerView
{
    /// <summary>勾选控件的触控命中区边长（SETTINGS-01：命中区独立于字形，保持 44dp）。</summary>
    internal const double CheckHitSizeDp = 44;

    /// <summary>
    /// 勾选框可见方框的标称边长：勾选框在 32dp 矢量帧内绘制约 16–18dp 方框，居中绘制到 44dp
    /// 命中区后可见字形左右各留约 13dp 透明内缩。
    /// </summary>
    internal const double CheckBoxGlyphSizeDp = 18;

    private readonly Func<int> _count;
    private readonly Func<int, SettingsReorderItem> _itemAt;
    private readonly Action<int, int> _move;
    private readonly RowAdapter _adapter;
    private readonly ItemTouchHelper _touchHelper;

    /// <summary>建立可排序表。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="count">当前行数。</param>
    /// <param name="itemAt">按索引生成行模型（每次绑定时读取工作副本）。</param>
    /// <param name="move">把 from 行移动到 to 行（写回工作副本）。</param>
    public AndroidSettingsReorderList(Context context, Func<int> count,
        Func<int, SettingsReorderItem> itemAt, Action<int, int> move) : base(context)
    {
        _count = count;
        _itemAt = itemAt;
        _move = move;
        SetLayoutManager(new LinearLayoutManager(context, LinearLayoutManager.Vertical, false));
        NestedScrollingEnabled = false;
        OverScrollMode = OverScrollMode.Never;
        ClipToOutline = true;
        var background = new GradientDrawable();
        background.SetColor(AndroidUiTheme.ControlFill);
        background.SetCornerRadius((float)AndroidUiTheme.Dp(context, 10));
        Background = background;
        _adapter = new RowAdapter(this);
        SetAdapter(_adapter);
        AddItemDecoration(new Divider(context));
        _touchHelper = new ItemTouchHelper(new DragCallback(this));
        _touchHelper.AttachToRecyclerView(this);
    }

    protected override void OnMeasure(int widthSpec, int heightSpec)
        => base.OnMeasure(widthSpec, MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));

    /// <summary>行数。</summary>
    internal int RowCount => _count();

    /// <summary>创建行视图。</summary>
    internal RowView CreateRow() => new(Context!, this);

    /// <summary>按位置绑定行。</summary>
    internal void BindRow(RowView row, int position)
    {
        if (position < 0 || position >= _count()) return;
        row.Bind(_itemAt(position));
    }

    /// <summary>把行移动到目标位置并通知列表。</summary>
    internal void MoveRow(int from, int to)
    {
        int count = _count();
        if (from < 0 || from >= count || to < 0 || to >= count || from == to) return;
        _move(from, to);
        _adapter.NotifyItemMoved(from, to);
    }

    /// <summary>重新绑定所有行（外设连接变化或录制状态变化，不重建页面）。</summary>
    internal void NotifyAllRowsChanged() => _adapter.NotifyDataSetChanged();

    /// <summary>验收：点按指定行的勾选框，走真实的 CheckedChange 与工作副本写回路径。</summary>
    /// <param name="position">行位置。</param>
    /// <returns>行已实现并派发点按时 true。</returns>
    internal bool ToggleCheckForChecks(int position)
    {
        if (position < 0 || position >= _count()) return false;
        for (int index = 0; index < ChildCount; index++)
        {
            if (GetChildAt(index) is RowView row && GetChildAdapterPosition(row) == position
                && row.Width > 0)
            {
                row.ToggleCheckForChecks();
                return true;
            }
        }
        return false;
    }

    /// <summary>读取指定行真实视图的绑定可见性与读屏文本（验收使用）。</summary>
    internal RowSnapshot? SnapshotForChecks(int position)
    {
        if (position < 0 || position >= _count()) return null;
        var holder = FindViewHolderForAdapterPosition(position);
        if (holder?.ItemView is RowView row) return row.Snapshot();
        for (int index = 0; index < ChildCount; index++)
        {
            var child = GetChildAt(index);
            if (child is RowView candidate && GetChildAdapterPosition(candidate) == position)
                return candidate.Snapshot();
        }
        return null;
    }

    /// <summary>读取指定行真实视图的布局快照（验收使用）。</summary>
    /// <param name="position">行位置。</param>
    /// <returns>布局快照；行未实现时返回 null。</returns>
    internal RowLayoutSnapshot? LayoutForChecks(int position)
    {
        if (position < 0 || position >= _count()) return null;
        for (int index = 0; index < ChildCount; index++)
        {
            var child = GetChildAt(index);
            if (child is RowView candidate && GetChildAdapterPosition(candidate) == position)
                return candidate.LayoutSnapshot();
        }
        return null;
    }

    /// <summary>真实行视图状态；仅供验收断言。</summary>
    internal readonly record struct RowSnapshot(
        bool BindingControlsVisible,
        bool SubtitleVisible,
        string Subtitle,
        string AccessibilityText,
        string PrimaryChipText,
        string SecondaryChipText,
        bool PrimaryClearVisible,
        bool SecondaryClearVisible,
        bool IconVisible,
        string IconSymbol,
        int CheckToIconGap,
        int IconToTitleGap,
        bool CheckInactive,
        double CheckAlpha,
        bool HandleVisible);

    /// <summary>行布局快照（验收）：行高、勾选字形对齐、图标语义与文本容纳；仅供验收断言。</summary>
    internal readonly record struct RowLayoutSnapshot(
        int Height,
        int MinHeight,
        int CheckHitWidth,
        int CheckGlyphLeft,
        bool IconVisible,
        string IconSymbol,
        double IconFontSizeDp,
        double IconTextSizePx,
        double IconSlotDp,
        int IconSlotPx,
        bool IconIgnoredForAccessibility,
        bool SubtitleVisible,
        bool TitleEllipsized,
        bool SubtitleEllipsized,
        bool PrimaryChipEllipsized,
        bool SecondaryChipEllipsized,
        bool CheckInactive,
        double CheckAlpha,
        double HandleTextSizePx,
        int HandleColorArgb,
        int HandleHitWidth);

    private static string HotkeyBinding(string text, bool conflict)
        => conflict ? $"{text}{Strings.Settings.HotkeyConflictSuffix}" : text;

    /// <summary>开始拖动指定行。</summary>
    internal void StartDrag(View row)
    {
        var holder = GetChildViewHolder(row);
        if (holder != null) _touchHelper.StartDrag(holder);
    }

    /// <summary>行内排序菜单（上移/下移），不占用常驻按钮。</summary>
    internal void ShowMoveMenu(RowView row)
    {
        int position = GetChildAdapterPosition(row);
        int count = _count();
        if (position == NoPosition) return;
        var menu = new PopupMenu(Context!, row.HandleView);
        var up = menu.Menu!.Add(0, 0, 0, Strings.Settings.HotkeyMoveUp)!;
        up.SetEnabled(position > 0);
        var down = menu.Menu!.Add(0, 1, 1, Strings.Settings.HotkeyMoveDown)!;
        down.SetEnabled(position < count - 1);
        menu.MenuItemClick += (_, args) =>
        {
            if (args.Item?.ItemId == 0) MoveRow(position, position - 1);
            else if (args.Item?.ItemId == 1) MoveRow(position, position + 1);
            // SETTINGS-08：手机形态可排序表的未生效勾号随新顺序即时重算。
            NotifyAllRowsChanged();
        };
        menu.Show();
    }

    /// <summary>行模型：勾选、主文本、可选副文本与读屏描述；快捷键行另带主/次绑定控件。</summary>
    internal sealed class SettingsReorderItem
    {
        internal SettingsReorderItem(string title, string? subtitle, Func<bool> getChecked,
            Action<bool> setChecked, string? accessibilityDescription = null,
            SettingsViewModel.HotkeyItem? hotkey = null, Func<bool>? recordingEnabled = null,
            Action<bool>? beginRecording = null, Action<bool>? clearBinding = null,
            Func<bool, bool>? isRecording = null, bool showHandle = true, Func<bool>? inactiveCheck = null)
        {
            ShowHandle = showHandle;
            InactiveCheck = inactiveCheck;
            Title = title;
            Subtitle = subtitle;
            GetChecked = getChecked;
            SetChecked = setChecked;
            AccessibilityDescription = accessibilityDescription;
            Hotkey = hotkey;
            RecordingEnabled = recordingEnabled;
            BeginRecording = beginRecording;
            ClearBinding = clearBinding;
            IsRecording = isRecording;
        }

        internal string Title { get; }
        internal string? Subtitle { get; }
        internal Func<bool> GetChecked { get; }
        internal Action<bool> SetChecked { get; }
        internal string? AccessibilityDescription { get; }
        /// <summary>快捷键行对应的共享工作副本项；其他表为 null。</summary>
        internal SettingsViewModel.HotkeyItem? Hotkey { get; }
        /// <summary>当前是否应显示录制/清空控件（外设能力实时判断）。</summary>
        internal Func<bool>? RecordingEnabled { get; }
        /// <summary>开始录制主/次绑定。</summary>
        internal Action<bool>? BeginRecording { get; }
        /// <summary>清空主/次绑定。</summary>
        internal Action<bool>? ClearBinding { get; }
        /// <summary>主/次绑定是否正在录制。</summary>
        internal Func<bool, bool>? IsRecording { get; }
        /// <summary>是否显示行尾排序把手；单项开关行（上一张/下一张）为 false。</summary>
        internal bool ShowHandle { get; }
        /// <summary>已勾选但当前形态下不生效（手机形态仅淡化勾号，行与勾选仍可操作）。</summary>
        internal Func<bool>? InactiveCheck { get; }
    }

    /// <summary>设配器：行数取工作副本，内容在绑定时读取。</summary>
    private sealed class RowAdapter : RecyclerView.Adapter
    {
        private readonly AndroidSettingsReorderList _owner;

        public RowAdapter(AndroidSettingsReorderList owner) => _owner = owner;

        public override int ItemCount => _owner._count();

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
            => new RowHolder(_owner.CreateRow());

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is RowHolder rowHolder) _owner.BindRow(rowHolder.Row, position);
        }
    }

    /// <summary>行 Holder。</summary>
    private sealed class RowHolder : RecyclerView.ViewHolder
    {
        internal RowView Row { get; }

        public RowHolder(RowView row) : base(row) => Row = row;
    }

    /// <summary>
    /// 行：勾选框、命令图标（控制栏功能行）、标题/副标题、行尾把手；快捷键行在标题下按外设能力显示主/次绑定与录制控件。
    /// 把手轻点开菜单，长按开始拖拽。
    /// </summary>
    internal sealed class RowView : LinearLayout
    {
        private readonly AndroidSettingsReorderList _owner;
        private readonly MaterialCheckBox _check;
        private readonly global::Android.Content.Res.ColorStateList? _defaultCheckTint;
        private readonly AndroidCommandIconView _icon;
        private readonly LinearLayout _column;
        private readonly TextView _title;
        private readonly TextView _subtitle;
        private readonly TextView _handle;
        private readonly LinearLayout _bindings;
        private readonly TextView _primaryChip;
        private readonly TextView _primaryClear;
        private readonly TextView _secondaryChip;
        private readonly TextView _secondaryClear;
        private readonly int _checkHit;
        private readonly int _checkGlyphInset;
        private readonly int _cardPadding;
        private readonly int _trailingPadding;
        private SettingsReorderItem? _item;
        private bool _binding;

        internal RowView(Context context, AndroidSettingsReorderList owner) : base(context)
        {
            _owner = owner;
            Orientation = Orientation.Vertical;
            LayoutParameters = new RecyclerView.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            double density = AndroidUiTheme.Density(context);
            _checkHit = (int)AndroidUiTheme.Dp(context, CheckHitSizeDp);
            int checkGlyph = (int)AndroidUiTheme.Dp(context, CheckBoxGlyphSizeDp);
            _checkGlyphInset = (_checkHit - checkGlyph) / 2;
            int gap = (int)AndroidUiTheme.Dp(context, DesignTokens.SettingsAndroidIconGap);
            _cardPadding = (int)AndroidUiTheme.Dp(context, DesignTokens.SettingsAndroidCardPaddingX);
            _trailingPadding = (int)(8 * density);
            // SETTINGS-15：可见勾选字形左缘对齐卡片 16dp 内容边；44dp 命中区只向卡片内边距延伸，不加宽行内容。
            // 行高与上下内边距按行内容在 Bind 时切换（单行紧凑 48 / 标准 52）。
            ApplyRowMetrics(compact: true);

            var line = new LinearLayout(context) { Orientation = Orientation.Horizontal };
            line.SetGravity(GravityFlags.CenterVertical);
            _check = new MaterialCheckBox(context);
            _defaultCheckTint = _check.ButtonTintList;
            _check.CheckedChange += (_, args) =>
            {
                if (_binding) return;
                _item?.SetChecked(args.IsChecked);
                UpdateDescription();
            };
            // SETTINGS-01：勾选字形 → 命令图标 → 命令名视觉间距同为 settings.android.icon.gap；
            // 图标左边距扣除 44dp 命中区相对可见字形的透明内缩，命中区本身不缩小。
            _icon = new AndroidCommandIconView(context) { Visibility = ViewStates.Gone };
            int iconLeftMargin = _checkGlyphInset + checkGlyph + gap - _checkHit;
            var iconParameters = new LayoutParams(LayoutParams.WrapContent, LayoutParams.WrapContent)
            {
                LeftMargin = iconLeftMargin,
                RightMargin = gap,
            };

            _column = new LinearLayout(context) { Orientation = Orientation.Vertical };
            _title = new TextView(context) { TextSize = 15 };
            _title.SetTextColor(AndroidUiTheme.TextPrimary);
            _subtitle = new TextView(context) { TextSize = 12 };
            _subtitle.SetTextColor(AndroidUiTheme.TextSecondary);
            _subtitle.SetPadding(0, (int)(2 * density), 0, 0);
            _column.AddView(_title, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
            _column.AddView(_subtitle, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

            _handle = new TextView(context)
            {
                Text = AndroidIcons.DragHandle,
                Gravity = GravityFlags.Center,
            };
            // SETTINGS-15@android：行尾拖拽把手三横线按令牌缩小并用三级色弱化，触控命中区保持 44dp。
            _handle.SetTextSize(global::Android.Util.ComplexUnitType.Dip,
                (float)DesignTokens.SettingsAndroidDragHandleFontSize);
            _handle.SetTypeface(AndroidUiTheme.IconTypeface(context), TypefaceStyle.Normal);
            _handle.SetTextColor(AndroidUiTheme.TextTertiary);
            _handle.Clickable = true;
            _handle.Focusable = true;
            _handle.LongClickable = true;
            _handle.ContentDescription = Strings.Settings.HotkeyReorderHandleAria;
            _handle.Click += (_, _) => _owner.ShowMoveMenu(this);
            _handle.LongClick += (_, args) =>
            {
                args.Handled = true;
                _owner.StartDrag(this);
            };

            line.AddView(_check, new LayoutParams(_checkHit, _checkHit));
            line.AddView(_icon, iconParameters);
            line.AddView(_column, new LayoutParams(0, LayoutParams.WrapContent, 1));
            line.AddView(_handle, new LayoutParams(_checkHit, _checkHit));
            AddView(line, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

            _bindings = new LinearLayout(context) { Orientation = Orientation.Vertical };
            _bindings.SetPadding((int)(44 * density), (int)(2 * density), 0, (int)(2 * density));
            _bindings.Visibility = ViewStates.Gone;
            (_primaryChip, _primaryClear) = BuildBindingLine(context, true);
            (_secondaryChip, _secondaryClear) = BuildBindingLine(context, false);
            _bindings.AddView(Line(context, _primaryChip, _primaryClear));
            _bindings.AddView(Line(context, _secondaryChip, _secondaryClear));
            AddView(_bindings, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        }

        /// <summary>构建一行“绑定按钮 + 清空按钮”。</summary>
        private (TextView Chip, TextView Clear) BuildBindingLine(Context context, bool primary)
        {
            var chip = new TextView(context)
            {
                TextSize = 12,
                Gravity = GravityFlags.CenterVertical,
                Clickable = true,
                Focusable = true,
            };
            chip.SetTextColor(AndroidUiTheme.TextPrimary);
            var background = new GradientDrawable();
            background.SetColor(AndroidUiTheme.Divider);
            background.SetCornerRadius(AndroidUiTheme.Dp(context, 6));
            background.SetStroke(Math.Max(1, (int)AndroidUiTheme.Dp(context, 1)),
                AndroidUiTheme.FromToken(DesignTokens.ColorToolbarCommandBorder));
            chip.Background = background;
            chip.SetPadding((int)AndroidUiTheme.Dp(context, 10), (int)AndroidUiTheme.Dp(context, 6),
                (int)AndroidUiTheme.Dp(context, 10), (int)AndroidUiTheme.Dp(context, 6));
            chip.SetMinimumHeight((int)AndroidUiTheme.Dp(context, 44));
            chip.Click += (_, _) =>
            {
                if (_item?.BeginRecording == null) return;
                _item.BeginRecording(primary);
            };

            var clear = new TextView(context)
            {
                Text = AndroidIcons.Clear,
                Gravity = GravityFlags.Center,
                Clickable = true,
                Focusable = true,
            };
            clear.SetTextSize(global::Android.Util.ComplexUnitType.Dip, 16);
            clear.SetTypeface(AndroidUiTheme.IconTypeface(context), TypefaceStyle.Normal);
            clear.SetTextColor(AndroidUiTheme.TextSecondary);
            clear.SetMinimumWidth((int)AndroidUiTheme.Dp(context, 44));
            clear.Click += (_, _) => _item?.ClearBinding?.Invoke(primary);
            return (chip, clear);
        }

        /// <summary>把绑定按钮与清空按钮放进一行。</summary>
        private static LinearLayout Line(Context context, TextView chip, TextView clear)
        {
            var line = new LinearLayout(context) { Orientation = Orientation.Horizontal };
            line.SetGravity(GravityFlags.CenterVertical);
            var parameters = new LayoutParams(0, LayoutParams.WrapContent, 1);
            line.AddView(chip, parameters);
            line.AddView(clear, new LayoutParams((int)AndroidUiTheme.Dp(context, 44), (int)AndroidUiTheme.Dp(context, 44)));
            return line;
        }

        /// <summary>排序把手的锚点视图。</summary>
        internal View HandleView => _handle;

        /// <summary>
        /// SETTINGS-15：单行紧凑内容（纯触控控制功能、EXIF 显示）取 48dp 最小行高与 2dp 上下内边距；
        /// 带扩展名副文本的文件格式行、显示键鼠绑定控件的控制功能行恢复标准行高（52dp / 8dp）并按内容增高。
        /// </summary>
        /// <param name="compact">是否单行紧凑行。</param>
        private void ApplyRowMetrics(bool compact)
        {
            var context = Context!;
            int paddingY = (int)AndroidUiTheme.Dp(context, compact
                ? DesignTokens.SettingsAndroidListRowPaddingY
                : DesignTokens.SettingsAndroidListRowStandardPaddingY);
            int minimumHeight = (int)AndroidUiTheme.Dp(context, compact
                ? DesignTokens.SettingsAndroidListRowMinHeight
                : DesignTokens.SettingsAndroidRowMinHeight);
            SetPadding(_cardPadding - _checkGlyphInset, paddingY, _trailingPadding, paddingY);
            SetMinimumHeight(minimumHeight);
        }

        /// <summary>绑定行模型；程序化勾选不写回工作副本。</summary>
        internal void Bind(SettingsReorderItem item)
        {
            _item = item;
            _binding = true;
            _check.Checked = item.GetChecked();
            _binding = false;
            // SETTINGS-08：手机形态勾选但未在控制栏生效的命令只淡化勾号（浅灰白、低不透明度），
            // 行、把手与勾选操作照常可用；读屏在 UpdateDescription 里区分实际显示状态。
            bool inactive = item.GetChecked() && (item.InactiveCheck?.Invoke() ?? false);
            _check.Alpha = inactive ? (float)DesignTokens.SettingsPhoneInactiveCheckOpacity : 1f;
            _check.ButtonTintList = inactive
                ? global::Android.Content.Res.ColorStateList.ValueOf(AndroidUiTheme.TextPrimary)
                : _defaultCheckTint;
            // SETTINGS-15：快捷键行只有显示键鼠绑定控件时才按标准行高；纯触控与 EXIF 表保持单行紧凑，
            // 文件格式行带扩展名副文本，直接按标准行高。
            ApplyRowMetrics(compact: item.Hotkey != null
                ? !(item.RecordingEnabled?.Invoke() ?? false)
                : string.IsNullOrWhiteSpace(item.Subtitle));
            _title.Text = item.Title;
            // SETTINGS-17：上一张/下一张是单项开关行，不显示排序把手，也不支持拖动。
            _handle.Visibility = item.ShowHandle ? ViewStates.Visible : ViewStates.Gone;
            // SETTINGS-01：控制栏功能行在勾选与命令名之间显示命令图标；文件格式与 EXIF 行不带图标。
            var hotkey = item.Hotkey;
            if (hotkey == null) _icon.Visibility = ViewStates.Gone;
            else _icon.Show(hotkey.Command);
            bool hasSubtitle = !string.IsNullOrWhiteSpace(item.Subtitle);
            _subtitle.Text = item.Subtitle ?? "";
            _subtitle.Visibility = hasSubtitle ? ViewStates.Visible : ViewStates.Gone;
            RefreshBindings();
        }

        /// <summary>
        /// 按实时外设能力刷新绑定区：有键盘/鼠标/触控板时显示主/次录制与清空；
        /// 纯触控时整块隐藏，不显示绑定文本或冲突。
        /// </summary>
        private void RefreshBindings()
        {
            var item = _item;
            var hotkey = item?.Hotkey;
            if (item == null || hotkey == null)
            {
                _bindings.Visibility = ViewStates.Gone;
                UpdateDescription();
                return;
            }

            bool editable = item.RecordingEnabled?.Invoke() ?? false;
            _bindings.Visibility = editable ? ViewStates.Visible : ViewStates.Gone;
            if (!editable)
            {
                _subtitle.Visibility = ViewStates.Gone;
                UpdateDescription();
                return;
            }

            _subtitle.Visibility = ViewStates.Gone;
            bool primaryRecording = item.IsRecording?.Invoke(true) ?? false;
            bool secondaryRecording = item.IsRecording?.Invoke(false) ?? false;
            string primary = primaryRecording ? Strings.Settings.HotkeyRecording : hotkey.PrimaryHotkeyText;
            string secondary = secondaryRecording ? Strings.Settings.HotkeyRecording : hotkey.SecondaryHotkeyText;
            string primaryLabel = Strings.Settings.HotkeyPrimaryLabel(
                HotkeyBinding(primary, hotkey.HasPrimaryConflict && !primaryRecording));
            string secondaryLabel = Strings.Settings.HotkeySecondaryLabel(
                HotkeyBinding(secondary, hotkey.HasSecondaryConflict && !secondaryRecording));
            _primaryChip.Text = primaryLabel;
            _primaryChip.SetTextColor(primaryRecording ? AndroidUiTheme.Accent
                : hotkey.HasPrimaryConflict ? AndroidUiTheme.ErrorText : AndroidUiTheme.TextPrimary);
            _primaryChip.ContentDescription = $"{hotkey.Name} {primaryLabel}"
                + (primaryRecording ? Strings.Settings.HotkeyRecordingAriaSuffix : string.Empty);
            _primaryClear.Enabled = !primaryRecording;
            _primaryClear.Alpha = primaryRecording ? .35f : 1f;
            _primaryClear.ContentDescription = Strings.Settings.HotkeyClearPrimaryAria(hotkey.Name);

            _secondaryChip.Text = secondaryLabel;
            _secondaryChip.SetTextColor(secondaryRecording ? AndroidUiTheme.Accent
                : hotkey.HasSecondaryConflict ? AndroidUiTheme.ErrorText : AndroidUiTheme.TextPrimary);
            _secondaryChip.ContentDescription = $"{hotkey.Name} {secondaryLabel}"
                + (secondaryRecording ? Strings.Settings.HotkeyRecordingAriaSuffix : string.Empty);
            _secondaryClear.Enabled = !secondaryRecording;
            _secondaryClear.Alpha = secondaryRecording ? .35f : 1f;
            _secondaryClear.ContentDescription = Strings.Settings.HotkeyClearSecondaryAria(hotkey.Name);
            UpdateDescription();
        }

        /// <summary>同步行与勾选框的读屏描述；纯触控不朗读绑定。</summary>
        private void UpdateDescription()
        {
            if (_item == null) return;
            string description = _item.AccessibilityDescription
                ?? $"{_item.Title}，{(_item.GetChecked() ? Strings.Settings.ControlEnabled : Strings.Settings.ControlDisabled)}";
            if (_item.GetChecked() && _item.InactiveCheck?.Invoke() == true)
                description += Strings.Settings.ControlHiddenOnPhoneSuffix;
            bool editable = _item.RecordingEnabled?.Invoke() ?? false;
            if (editable && _item.Hotkey is { } hotkey)
            {
                description += $"，{Strings.Settings.HotkeyPrimaryLabel(HotkeyBinding(hotkey.PrimaryHotkeyText, hotkey.HasPrimaryConflict))}"
                    + $"，{Strings.Settings.HotkeySecondaryLabel(HotkeyBinding(hotkey.SecondaryHotkeyText, hotkey.HasSecondaryConflict))}";
            }
            ContentDescription = description;
            _check.ContentDescription = description;
            _handle.ContentDescription = _item.ShowHandle
                ? $"{_item.Title} {Strings.Settings.HotkeyReorderHandleAria}"
                : string.Empty;
        }

        /// <summary>真实视图状态快照（验收）。</summary>
        internal RowSnapshot Snapshot()
        {
            bool bindings = _bindings.Visibility == ViewStates.Visible;
            bool inactive = (_item?.GetChecked() ?? false) && (_item?.InactiveCheck?.Invoke() ?? false);
            return new RowSnapshot(bindings, _subtitle.Visibility == ViewStates.Visible,
                _subtitle.Text ?? string.Empty, ContentDescription ?? string.Empty,
                _primaryChip.Text ?? string.Empty, _secondaryChip.Text ?? string.Empty,
                bindings, bindings,
                _icon.Visibility == ViewStates.Visible,
                _icon.Symbol,
                _icon.Left - _check.Right,
                _column.Left - _icon.Right,
                inactive, _check.Alpha,
                _handle.Visibility == ViewStates.Visible);
        }

        /// <summary>验收：点按勾选框，走与用户点按相同的写回路径。</summary>
        internal void ToggleCheckForChecks() => _check.PerformClick();

        /// <summary>行布局快照（验收）：行高、勾选字形对齐、图标语义与文本容纳。</summary>
        internal RowLayoutSnapshot LayoutSnapshot()
        {
            int glyph = (int)AndroidUiTheme.Dp(Context!, CheckBoxGlyphSizeDp);
            bool inactive = (_item?.GetChecked() ?? false) && (_item?.InactiveCheck?.Invoke() ?? false);
            return new RowLayoutSnapshot(Height, MinimumHeight, _check.Width,
                ((View)_check.Parent!).Left + _check.Left + Math.Max(0, (_check.Width - glyph) / 2),
                _icon.Visibility == ViewStates.Visible, _icon.Symbol,
                _icon.FontSizeDp, _icon.GlyphTextSizePx, AndroidCommandIconView.SlotSizeDp, _icon.SlotPx,
                _icon.ImportantForAccessibility == ImportantForAccessibility.No,
                _subtitle.Visibility == ViewStates.Visible,
                _title.Ellipsize != null, _subtitle.Ellipsize != null,
                _primaryChip.Ellipsize != null, _secondaryChip.Ellipsize != null,
                inactive, _check.Alpha,
                _handle.TextSize, _handle.CurrentTextColor, _handle.Width);
        }
    }

    /// <summary>行间 1dp 分隔线。</summary>
    private sealed class Divider : RecyclerView.ItemDecoration
    {
        private readonly int _height;
        private readonly Paint _paint;

        internal Divider(Context context)
        {
            _height = Math.Max(1, (int)AndroidUiTheme.Dp(context, DesignTokens.ShellDividerThickness));
            _paint = AndroidUiTheme.Paint(AndroidUiTheme.FromToken(DesignTokens.ColorDivider));
        }

        public override void OnDraw(Canvas canvas, RecyclerView parent, RecyclerView.State state)
        {
            for (int index = 0; index < parent.ChildCount - 1; index++)
            {
                var child = parent.GetChildAt(index);
                if (child == null) continue;
                float y = child.Bottom + child.TranslationY;
                canvas.DrawRect(parent.PaddingLeft, y,
                    parent.Width - parent.PaddingRight, y + _height, _paint);
            }
        }
    }

    /// <summary>拖拽回调：仅上下整行移动，删除上/下按钮。</summary>
    private sealed class DragCallback : ItemTouchHelper.Callback
    {
        private readonly AndroidSettingsReorderList _owner;

        internal DragCallback(AndroidSettingsReorderList owner) => _owner = owner;

        public override int GetMovementFlags(RecyclerView recyclerView, RecyclerView.ViewHolder viewHolder)
            => MakeMovementFlags(ItemTouchHelper.Up | ItemTouchHelper.Down, 0);

        public override bool OnMove(RecyclerView recyclerView, RecyclerView.ViewHolder source,
            RecyclerView.ViewHolder target)
        {
            int from = source.BindingAdapterPosition;
            int to = target.BindingAdapterPosition;
            if (from == RecyclerView.NoPosition || to == RecyclerView.NoPosition || from == to) return false;
            _owner.MoveRow(from, to);
            return true;
        }

        public override void OnSwiped(RecyclerView.ViewHolder viewHolder, int direction) { }

        // SETTINGS-08：拖拽结束按最终顺序重算手机形态的未生效勾号；拖动过程中不打断 ItemTouchHelper。
        public override void ClearView(RecyclerView recyclerView, RecyclerView.ViewHolder viewHolder)
        {
            base.ClearView(recyclerView, viewHolder);
            recyclerView.Post(_owner.NotifyAllRowsChanged);
        }

        // SETTINGS-15：拖动只由行尾把手触发，整行长按不误触。
        public override bool IsLongPressDragEnabled => false;

        public override bool IsItemViewSwipeEnabled => false;
    }
}
