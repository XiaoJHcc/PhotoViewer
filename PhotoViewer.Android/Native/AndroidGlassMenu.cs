using System;
using System.Collections.Generic;
using System.Globalization;
using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Util;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;
using AndroidX.Core.View;
using AndroidX.Core.View.Accessibility;
using PhotoViewer.Core.Design;
using static Android.Views.ViewGroup.LayoutParams;

namespace PhotoViewer.Android.Native;

/// <summary>MENU-03 / FILTER-08：窗口内玻璃菜单共用的行、分组和安全区定位。</summary>
internal sealed class AndroidGlassMenu : LinearLayout
{
    private readonly int _padding;
    private readonly Rect _available;
    private readonly int _menuWidth;

    internal AndroidGlassMenu(AndroidGlassPopupLayer layer, Rect anchor) : base(layer.Context!)
    {
        Orientation = Orientation.Vertical;
        ImportantForAccessibility = ImportantForAccessibility.No;
        _padding = Px(DesignTokens.MenuMobilePaddingAndroid);
        SetPadding(_padding, _padding, _padding, _padding);
        var safe = layer.MenuSafeInsets;
        int margin = Px(DesignTokens.MenuMobileEdgeMargin);
        _available = new Rect(Px(safe.Left) + margin, Px(safe.Top) + margin,
            layer.Width - Px(safe.Right) - margin, layer.Height - Px(safe.Bottom) - margin);
        _menuWidth = Math.Min(Math.Max(Px(DesignTokens.MenuMobileWidth), anchor.Width()), _available.Width());
    }

    internal void AddGroup(IReadOnlyList<Row> rows, bool preferCompact = false)
    {
        if (rows.Count == 0) return;
        if (ChildCount > 0)
        {
            int inset = Math.Max(0, Px(DesignTokens.MenuSeparatorInsetAndroid) - _padding);
            int gap = Px(DesignTokens.MenuMobileSeparatorPaddingY);
            var line = new View(Context!) { ImportantForAccessibility = ImportantForAccessibility.No };
            line.SetBackgroundColor(AndroidUiTheme.FromToken(DesignTokens.ColorMenuSeparator));
            AddView(line, new LayoutParams(MatchParent, 1)
            {
                LeftMargin = inset, RightMargin = inset, TopMargin = gap, BottomMargin = gap,
            });
        }

        int columnGap = Px(DesignTokens.MenuMobileSortGap);
        int cellWidth = (_menuWidth - 2 * _padding - (rows.Count - 1) * columnGap) / rows.Count;
        bool compact = preferCompact;
        if (compact)
            foreach (var row in rows)
                if (!row.FitsCompact(cellWidth)) { compact = false; break; }

        if (!compact)
        {
            foreach (var row in rows)
            {
                row.Build(compact: false);
                AddView(row, new LayoutParams(MatchParent, WrapContent));
            }
            return;
        }

        var options = new LinearLayout(Context!) { Orientation = Orientation.Horizontal };
        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            row.Build(compact: true);
            options.AddView(row, new LayoutParams(0, WrapContent, 1)
            {
                MarginStart = index > 0 ? columnGap : 0,
            });
        }
        AddView(options, new LayoutParams(MatchParent, WrapContent));
    }

    internal AndroidGlassPopupSession? Show(AndroidGlassPopupLayer layer, Rect anchor, string title,
        View? entry, Action onClosed, bool anchoredToButton)
    {
        if (_menuWidth <= 0 || _available.Height() <= 0 || ChildCount == 0) return null;
        Measure(MeasureSpec.MakeMeasureSpec(_menuWidth, MeasureSpecMode.Exactly),
            MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));
        int height = Math.Min(MeasuredHeight, _available.Height());
        if (height <= 0) return null;
        int gap = anchoredToButton ? Px(DesignTokens.MenuAndroidAnchorGap) : 0;
        int x = anchoredToButton && anchor.CenterX() > _available.CenterX()
            ? anchor.Right - _menuWidth : anchor.Left;
        int y = anchor.Bottom + gap;
        int above = anchor.Top - gap - height;
        if (anchoredToButton && y + height > _available.Bottom && above >= _available.Top) y = above;
        x = Math.Clamp(x, _available.Left, _available.Right - _menuWidth);
        y = Math.Clamp(y, _available.Top, _available.Bottom - height);
        using var frame = new Rect(x, y, x + _menuWidth, y + height);
        View content = this;
        if (height < MeasuredHeight)
        {
            var scroll = new ScrollView(Context!) { DescendantFocusability = DescendantFocusability.AfterDescendants };
            scroll.AddView(this, new FrameLayout.LayoutParams(MatchParent, WrapContent));
            content = scroll;
        }
        return layer.Show(new AndroidGlassPopupRequest(content, frame, DesignTokens.MenuMobileCornerRadiusAndroid,
            AndroidUiTheme.FromToken(DesignTokens.ColorPopupBackground),
            AndroidUiTheme.FromToken(DesignTokens.ColorPopupBorder), 1, title, entry, onClosed, GlassPopupAppearance.Menu));
    }

    /// <summary>
    /// MENU-09@android：将本菜单作为二级菜单原位叠加在一级入口行上方（对齐 iOS 原生二级菜单）；
    /// 顶行复现原入口并与一级入口行垂直对齐，宽度沿用一级面板宽度，超高时夹入安全区并可滚。
    /// </summary>
    internal AndroidGlassPopupSession? ShowAsSubmenu(AndroidGlassPopupLayer layer, View anchorRow, Rect parentFrame,
        string title, Action? onClosed = null)
    {
        int width = Math.Min(Math.Max(parentFrame.Width(), _menuWidth), _available.Width());
        if (width <= 0 || _available.Height() <= 0 || ChildCount == 0) return null;
        Measure(MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly),
            MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));
        int height = Math.Min(MeasuredHeight, _available.Height());
        if (height <= 0) return null;
        using var rowAnchor = WindowAnchor(layer, anchorRow);
        int x = Math.Clamp(parentFrame.Left, _available.Left, _available.Right - width);
        int y = Math.Clamp(rowAnchor.Top - _padding, _available.Top, _available.Bottom - height);
        using var frame = new Rect(x, y, x + width, y + height);
        View content = this;
        if (height < MeasuredHeight)
        {
            var scroll = new ScrollView(Context!) { DescendantFocusability = DescendantFocusability.AfterDescendants };
            scroll.AddView(this, new FrameLayout.LayoutParams(MatchParent, WrapContent));
            content = scroll;
        }
        return layer.ShowSubmenu(new AndroidGlassPopupRequest(content, frame, DesignTokens.MenuMobileCornerRadiusAndroid,
            AndroidUiTheme.FromToken(DesignTokens.ColorPopupBackground),
            AndroidUiTheme.FromToken(DesignTokens.ColorPopupBorder), 1, title, anchorRow, onClosed, GlassPopupAppearance.Menu));
    }

    internal static Rect WindowAnchor(AndroidGlassPopupLayer layer, View view)
    {
        var location = new int[2];
        view.GetLocationOnScreen(location);
        using var screen = new Rect(location[0], location[1], location[0] + view.Width, location[1] + view.Height);
        return layer.ToWindow(screen);
    }

    private int Px(double dp) => AndroidUiTheme.DpPx(this, dp);

    internal sealed class Row : LinearLayout
    {
        private readonly TextView _label;
        private readonly TextView? _subtitle;
        private readonly CountBadgeView _count;
        private readonly string _glyph;
        private readonly string? _trailingGlyph;
        private readonly bool _omitCheckSlot;
        private readonly bool _boldLabel;
        private readonly Color _foreground;
        private View? _mark;
        private bool _compact;
        private bool? _checked;
        private float _cornerRadius = -1f;

        internal Row(Context context, string label, string glyph, bool? check, Action activate,
            bool enabled = true, int? count = null, bool countLoading = false,
            string? subtitle = null, string? trailingGlyph = null, bool omitCheckSlot = false,
            bool boldLabel = false) : base(context)
        {
            _glyph = glyph;
            _trailingGlyph = trailingGlyph;
            _omitCheckSlot = omitCheckSlot;
            _boldLabel = boldLabel;
            _checked = check;
            _foreground = enabled ? AndroidUiTheme.TextPrimary : AndroidUiTheme.FromToken(DesignTokens.ColorMenuForegroundDisabled);
            _label = new TextView(context) { Text = label, ImportantForAccessibility = ImportantForAccessibility.No };
            _label.SetTextColor(_foreground);
            if (boldLabel) _label.SetTypeface(_label.Typeface, TypefaceStyle.Bold);
            if (!string.IsNullOrEmpty(subtitle))
            {
                _subtitle = new TextView(context)
                {
                    Text = subtitle,
                    ImportantForAccessibility = ImportantForAccessibility.No,
                };
                _subtitle.SetTextSize(ComplexUnitType.Sp, (float)DesignTokens.MenuMobileCountFontSize - 1f);
                _subtitle.SetTextColor(AndroidUiTheme.FromToken(
                    enabled ? DesignTokens.ColorMenuShortcut : DesignTokens.ColorMenuForegroundDisabled));
                _subtitle.FontFeatureSettings = "tnum";
                _subtitle.SetSingleLine(true);
            }
            _count = new CountBadgeView(context);
            SetGravity(GravityFlags.CenterVertical);
            Clickable = enabled;
            Focusable = enabled;
            Enabled = enabled;
            ContentDescription = !string.IsNullOrEmpty(subtitle) ? $"{label}，{subtitle}" : label;
            ImportantForAccessibility = ImportantForAccessibility.Yes;
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) DefaultFocusHighlightEnabled = false;
            ViewCompat.SetAccessibilityDelegate(this, new RowAccessibility(this));
            if (enabled) Click += (_, _) => activate();
            SetCount(count, countLoading);
        }

        internal bool Marked => _compact ? Selected : _mark?.Visibility == ViewStates.Visible;

        internal bool FitsCompact(int width)
        {
            _label.TextSize = (float)DesignTokens.MenuMobileSortFontSize;
            return _label.Paint!.MeasureText(_label.Text) + 2 * Px(DesignTokens.MenuMobileRowPaddingXAndroid) <= width;
        }

        internal void Build(bool compact)
        {
            _compact = compact;
            int padX = Px(DesignTokens.MenuMobileRowPaddingXAndroid);
            int padY = Px(DesignTokens.MenuAndroidRowPaddingY);
            int startPad = !compact && _omitCheckSlot ? Px(DesignTokens.MenuCountTrailingInset) : padX;
            SetPadding(startPad, padY, padX, padY);
            SetMinimumHeight(Px(compact ? DesignTokens.MenuMobileSortHeight : DesignTokens.MenuMobileRowHeightAndroid));
            int iconSize = Px(DesignTokens.MenuMobileIconSizeAndroid);
            var icon = new AndroidGlyphView(Context!, _glyph, DesignTokens.MenuMobileIconFontSizeAndroid, _foreground,
                DesignTokens.MenuMobileIconSizeAndroid);
            if (compact)
            {
                Orientation = Orientation.Vertical;
                SetGravity(GravityFlags.Center);
                _label.TextSize = (float)DesignTokens.MenuMobileSortFontSize;
                _label.Gravity = GravityFlags.Center;
                AddView(icon, new LayoutParams(iconSize, iconSize)
                {
                    BottomMargin = Px(DesignTokens.MenuMobileSortIconGap),
                });
                AddView(_label, new LayoutParams(MatchParent, WrapContent));
            }
            else
            {
                Orientation = Orientation.Horizontal;
                _label.TextSize = (float)DesignTokens.MenuMobileRowFontSizeAndroid;
                if (!_omitCheckSlot)
                {
                    _mark = new AndroidGlyphView(Context!, AndroidIcons.Check, DesignTokens.MenuCheckFontSize, _foreground,
                        DesignTokens.MenuCheckSize);
                    int markSize = Px(DesignTokens.MenuCheckSize);
                    AddView(_mark, new LayoutParams(markSize, markSize) { MarginEnd = Px(DesignTokens.MenuCheckGap) });
                }
                AddView(icon, new LayoutParams(iconSize, iconSize) { MarginEnd = Px(DesignTokens.MenuIconGap) });
                if (_subtitle != null)
                {
                    var stack = new LinearLayout(Context!)
                    {
                        Orientation = Orientation.Vertical,
                        ImportantForAccessibility = ImportantForAccessibility.No,
                    };
                    stack.AddView(_label, new LayoutParams(MatchParent, WrapContent));
                    stack.AddView(_subtitle, new LayoutParams(MatchParent, WrapContent));
                    AddView(stack, new LayoutParams(0, WrapContent, 1));
                }
                else
                {
                    AddView(_label, new LayoutParams(0, WrapContent, 1));
                }
                if (!string.IsNullOrEmpty(_trailingGlyph))
                {
                    var chevronColor = AndroidUiTheme.FromToken(
                        Enabled ? DesignTokens.ColorMenuShortcut : DesignTokens.ColorMenuForegroundDisabled);
                    var trailing = new AndroidGlyphView(Context!, _trailingGlyph, DesignTokens.MenuMobileCountFontSize,
                        chevronColor, DesignTokens.MenuCheckSize);
                    int trailingSize = Px(DesignTokens.MenuCheckSize);
                    AddView(trailing, new LayoutParams(trailingSize, trailingSize)
                    {
                        MarginStart = Px(DesignTokens.MenuIconGap),
                        MarginEnd = Px(DesignTokens.MenuCountTrailingInset - DesignTokens.MenuMobileRowPaddingXAndroid),
                    });
                }
                else
                {
                    // FILTER-04：条件文案占满剩余宽度，尾随张数按自身宽度右对齐，不被文案挤出。
                    AddView(_count, new LayoutParams(WrapContent, WrapContent)
                    {
                        MarginStart = Px(DesignTokens.MenuCountGap),
                        MarginEnd = Px(DesignTokens.MenuCountTrailingInset - DesignTokens.MenuMobileRowPaddingXAndroid),
                    });
                }
            }
            ApplyCheck();
        }

        /// <summary>FILTER-04：原地更新条件张数或未就绪流光，不重建菜单行。</summary>
        internal void SetCount(int? count, bool loading)
        {
            bool hasTail = loading || count.HasValue;
            _label.SetSingleLine(hasTail);
            _label.Ellipsize = hasTail ? global::Android.Text.TextUtils.TruncateAt.End : null;
            _count.SetState(count, loading);
            if (!loading && count.HasValue)
                ContentDescription = $"{_label.Text}，{count.Value.ToString(CultureInfo.InvariantCulture)}";
            else if (_subtitle != null && !string.IsNullOrEmpty(_subtitle.Text))
                ContentDescription = $"{_label.Text}，{_subtitle.Text}";
            else
                ContentDescription = _label.Text;
        }

        internal string? CountTextForChecks
            => _count.Visibility == ViewStates.Visible ? _count.VisibleTextForChecks : null;
        internal string? CountIconForChecks
            => _count.Visibility == ViewStates.Visible ? _count.LoadingIconForChecks : null;
        internal bool IsCountLoadingForChecks
            => _count.Visibility == ViewStates.Visible && _count.LoadingForChecks;

        protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
        {
            base.OnSizeChanged(w, h, oldw, oldh);
            float maxRadius = Math.Min(w, h) * 0.5f;
            float radius = _compact
                ? Math.Min(maxRadius, AndroidUiTheme.Dp(Context!, DesignTokens.MenuMobileSortCornerRadiusAndroid))
                : maxRadius;
            if (_cornerRadius == radius) return;
            _cornerRadius = radius;
            Background = MakeBackground(_compact);
        }

        internal void SetChecked(bool value)
        {
            if (_checked == value) return;
            _checked = value;
            ApplyCheck();
            SendAccessibilityEvent(global::Android.Views.Accessibility.EventTypes.WindowContentChanged);
        }

        private void ApplyCheck()
        {
            if (_compact) Selected = _checked == true;
            else if (_mark != null) _mark.Visibility = _checked == true ? ViewStates.Visible : ViewStates.Invisible;
        }

        private StateListDrawable MakeBackground(bool compact)
        {
            var states = new StateListDrawable();
            void Add(int[] state, uint color)
            {
                var fill = new GradientDrawable();
                fill.SetColor(AndroidUiTheme.FromToken(color));
                fill.SetCornerRadius(_cornerRadius);
                states.AddState(state, fill);
            }
            const int enabled = global::Android.Resource.Attribute.StateEnabled;
            if (compact)
            {
                const int selected = global::Android.Resource.Attribute.StateSelected;
                Add([enabled, selected, global::Android.Resource.Attribute.StateFocused], DesignTokens.ColorMenuItemPressed);
                Add([enabled, selected, global::Android.Resource.Attribute.StateHovered], DesignTokens.ColorMenuItemPressed);
            }
            Add([enabled, global::Android.Resource.Attribute.StatePressed], DesignTokens.ColorMenuItemPressed);
            Add([enabled, global::Android.Resource.Attribute.StateFocused], DesignTokens.ColorMenuItemHover);
            Add([enabled, global::Android.Resource.Attribute.StateHovered], DesignTokens.ColorMenuItemHover);
            if (compact) Add([global::Android.Resource.Attribute.StateSelected], DesignTokens.ColorMenuSortSelectedAndroid);
            Add([], 0);
            return states;
        }

        private int Px(double dp) => AndroidUiTheme.DpPx(this, dp);

        /// <summary>
        /// FILTER-04：菜单行末尾的弱化条件张数；未就绪时在数字位置显示 Fluent 三点图标，并由线性渐变的亮带扫过。
        /// 动画只在已附加且系统允许动画时运行，离窗、切回数字或释放时同步取消并清除着色器。
        /// </summary>
        private sealed class CountBadgeView : FrameLayout
        {
            private static readonly int BaseColor = AndroidUiTheme.FromToken(DesignTokens.ColorMenuShortcut).ToArgb();
            private static readonly int ShimmerHighlightColor = Color.Argb(0xE6, 255, 255, 255)!.ToArgb();

            private readonly TextView _text;
            private readonly AndroidGlyphView _icon;
            private ValueAnimator? _animator;
            private LinearGradient? _shader;
            private Matrix? _shaderMatrix;
            private float _shaderWidth;
            private bool _loading;
            private bool _attached;
            private bool _disposed;
            private float _progress;

            internal CountBadgeView(Context context) : base(context)
            {
                ImportantForAccessibility = ImportantForAccessibility.No;
                _text = new TextView(context) { ImportantForAccessibility = ImportantForAccessibility.No };
                _text.SetTextSize(ComplexUnitType.Sp, (float)DesignTokens.MenuMobileCountFontSize);
                _text.SetTextColor(AndroidUiTheme.FromToken(DesignTokens.ColorMenuShortcut));
                _text.FontFeatureSettings = "tnum";
                _text.SetSingleLine(true);
                _text.Gravity = GravityFlags.End | GravityFlags.CenterVertical;
                _text.Visibility = ViewStates.Gone;
                AddView(_text, new LayoutParams(WrapContent, WrapContent));
                _icon = new AndroidGlyphView(context, AndroidIcons.More, DesignTokens.MenuMobileCountFontSize,
                    AndroidUiTheme.FromToken(DesignTokens.ColorMenuShortcut));
                _icon.Visibility = ViewStates.Gone;
                AddView(_icon, new LayoutParams(_icon.SlotPx, _icon.SlotPx));
                Visibility = ViewStates.Gone;
            }

            internal bool LoadingForChecks => _loading;

            internal string? VisibleTextForChecks
                => _text.Visibility == ViewStates.Visible ? _text.Text : null;

            internal string? LoadingIconForChecks
                => _loading && _icon.Visibility == ViewStates.Visible ? _icon.Symbol : null;

            internal void SetState(int? count, bool loading)
            {
                if (_disposed) return;
                if (loading)
                {
                    _loading = true;
                    _text.Text = string.Empty;
                    _text.Visibility = ViewStates.Gone;
                    _icon.Visibility = ViewStates.Visible;
                    Visibility = ViewStates.Visible;
                    StartShimmer();
                    return;
                }

                _loading = false;
                StopShimmer();
                _icon.Visibility = ViewStates.Gone;
                if (count.HasValue)
                {
                    _text.Text = count.Value.ToString(CultureInfo.InvariantCulture);
                    _text.Visibility = ViewStates.Visible;
                    Visibility = ViewStates.Visible;
                }
                else
                {
                    _text.Text = string.Empty;
                    _text.Visibility = ViewStates.Gone;
                    Visibility = ViewStates.Gone;
                }
            }

            protected override void OnAttachedToWindow()
            {
                base.OnAttachedToWindow();
                _attached = true;
                if (_loading) StartShimmer();
            }

            protected override void OnDetachedFromWindow()
            {
                _attached = false;
                StopShimmer();
                base.OnDetachedFromWindow();
            }

            protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
            {
                base.OnSizeChanged(w, h, oldw, oldh);
                if (!_loading || _animator == null) return;
                UpdateShader();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_disposed)
                {
                    _disposed = true;
                    _attached = false;
                    StopShimmer(invalidate: false);
                }
                base.Dispose(disposing);
            }

            private void StartShimmer()
            {
                if (!_attached || !_loading || _animator != null) return;
                if (!AnimatorsEnabled())
                {
                    ClearShader();
                    return;
                }

                var animator = ValueAnimator.OfFloat(0f, 1f)!;
                animator.SetDuration(DesignTokens.MotionMenuCountShimmerDuration);
                animator.RepeatCount = ValueAnimator.Infinite;
                animator.SetInterpolator(new LinearInterpolator());
                animator.Update += (_, args) =>
                {
                    if (!ReferenceEquals(_animator, animator)) return;
                    _progress = args.Animation?.AnimatedFraction ?? 0f;
                    UpdateShader();
                };
                _animator = animator;
                UpdateShader();
                animator.Start();
            }

            private void StopShimmer(bool invalidate = true)
            {
                var animator = _animator;
                _animator = null;
                if (animator != null)
                {
                    animator.Cancel();
                    animator.Dispose();
                }
                ClearShader(invalidate);
            }

            private void UpdateShader()
            {
                if (!_loading || _animator == null || _disposed) return;
                float width = Math.Max(1f, Width);
                float band = Math.Max(1f, width * 0.75f);
                if (_shader == null || Math.Abs(_shaderWidth - width) > 0.5f)
                {
                    var previous = _shader;
                    _shaderWidth = width;
                    _shader = new LinearGradient(-band, 0f, band, 0f,
                        [BaseColor, ShimmerHighlightColor, BaseColor], [0f, 0.5f, 1f],
                        Shader.TileMode.Clamp!);
                    _icon.SetPaintShader(_shader);
                    previous?.Dispose();
                }

                _shaderMatrix ??= new Matrix();
                float center = -band + (width + 2f * band) * Math.Clamp(_progress, 0f, 1f);
                _shaderMatrix.SetTranslate(center, 0f);
                _shader.SetLocalMatrix(_shaderMatrix);
                _icon.InvalidateGlyph();
            }

            private void ClearShader(bool invalidate = true)
            {
                _icon.SetPaintShader(null);
                _shader?.Dispose();
                _shader = null;
                _shaderMatrix?.Dispose();
                _shaderMatrix = null;
                _shaderWidth = 0f;
                _progress = 0f;
                if (invalidate && !_disposed) _icon.InvalidateGlyph();
            }

            private bool AnimatorsEnabled()
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(26)) return ValueAnimator.AreAnimatorsEnabled();
                try
                {
                    return global::Android.Provider.Settings.Global.GetFloat(Context!.ContentResolver!,
                        global::Android.Provider.Settings.Global.AnimatorDurationScale, 1f) > 0f;
                }
                catch
                {
                    return true;
                }
            }
        }

        private sealed class RowAccessibility(Row row) : AccessibilityDelegateCompat
        {
            public override void OnInitializeAccessibilityNodeInfo(View? host, AccessibilityNodeInfoCompat? info)
            {
                base.OnInitializeAccessibilityNodeInfo(host, info);
                if (info == null || row._checked is not { } check) return;
                info.Checkable = true;
                info.Checked = check ? 1 : 0;
            }
        }
    }
}
