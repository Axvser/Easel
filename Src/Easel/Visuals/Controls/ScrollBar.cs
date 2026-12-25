using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Easel;
using Easel.Visuals;
using XamlBrush = Easel.Brush;
using XamlDrawing = Easel.Controls.XamlDrawing;
using XamlThickness = Easel.Controls.Thickness;

namespace Easel.Visuals.Controls;

/// <summary>A single-axis scroll bar with end arrows, a draggable thumb and keyboard paging.</summary>
/// <remarks>
/// <para>
/// <see cref="Maximum"/> is the largest <see cref="Value"/> the bar can reach, matching WPF and Avalonia scroll bars;
/// a <see cref="ScrollViewer"/> sets it to the content extent minus the viewport. <see cref="ViewportSize"/> is the
/// visible length and only sizes the thumb: <c>trackLength * ViewportSize / (Maximum - Minimum + ViewportSize)</c>.
/// A non-positive <see cref="ViewportSize"/> fills the track with the thumb.
/// </para>
/// <para>
/// Without a custom template the bar draws arrow buttons at both ends, a track and a rounded thumb in the current
/// theme. The arrow buttons step by <see cref="SmallChange"/> and repeat while held; pressing the track centers the
/// thumb on the pointer and starts a drag from there. A template is applied with the same name scope and
/// templated-parent rules as <see cref="ContentControl"/>; the optional <c>PART_Track</c>, <c>PART_Thumb</c>,
/// <c>PART_DecreaseRepeatButton</c> and <c>PART_IncreaseRepeatButton</c> parts replace the matching hit-test and
/// painting regions. A template that declares no parts falls back to the default chrome.
/// </para>
/// <para>
/// A press on a template repeat-button part pages by <see cref="LargeChange"/> and keeps paging while the pointer
/// stays down; the repeat stops at the bound, on pointer release or exit, and when the bar is disabled or its
/// template changes.
/// </para>
/// </remarks>
public class ScrollBar : VisualElement
{
    private const float BarThickness = 8f;
    private const float BarInset = 2f;
    private const float ArrowButtonLength = 12f;
    private const float BarHitPadding = 3f;
    private const float MinThumbLength = 24f;

    // 与 WPF 的 RepeatButton 同一节奏：按住先等一拍再连发，轻点不会变成连滚。
    private const int RepeatStartDelayMilliseconds = 400;
    private const int RepeatIntervalMilliseconds = 50;

    /// <summary>Whether the bar runs vertically (default) or horizontally.</summary>
    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
        nameof(Orientation), typeof(Orientation), typeof(ScrollBar),
        new PropertyMetadata(Orientation.Vertical) { AffectsMeasure = true, AffectsRender = true });

    /// <summary>The lowest value.</summary>
    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(ScrollBar),
        new PropertyMetadata(0d) { AffectsRender = true });

    /// <summary>The largest value the bar can reach.</summary>
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(ScrollBar),
        new PropertyMetadata(0d) { AffectsRender = true });

    /// <summary>The current scroll offset, clamped between <see cref="Minimum"/> and <see cref="Maximum"/>.</summary>
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(ScrollBar),
        new PropertyMetadata(0d) { AffectsRender = true });

    /// <summary>The visible length of the scrolled content, which sizes the thumb.</summary>
    public static readonly DependencyProperty ViewportSizeProperty = DependencyProperty.Register(
        nameof(ViewportSize), typeof(double), typeof(ScrollBar),
        new PropertyMetadata(0d) { AffectsRender = true });

    /// <summary>The distance an arrow key or a small step moves <see cref="Value"/>.</summary>
    public static readonly DependencyProperty SmallChangeProperty = DependencyProperty.Register(
        nameof(SmallChange), typeof(double), typeof(ScrollBar),
        new PropertyMetadata(16d));

    /// <summary>The distance a page key or a template repeat-button press moves <see cref="Value"/>.</summary>
    public static readonly DependencyProperty LargeChangeProperty = DependencyProperty.Register(
        nameof(LargeChange), typeof(double), typeof(ScrollBar),
        new PropertyMetadata(48d));

    /// <summary>A template applied directly to this bar, or <see langword="null"/> to use the style's template.</summary>
    public static readonly DependencyProperty TemplateProperty = DependencyProperty.Register(
        nameof(Template), typeof(VisualControlTemplate), typeof(ScrollBar),
        new PropertyMetadata(null) { AffectsMeasure = true });

    /// <summary>How much of the far end of the track a crossing scroll bar occupies.</summary>
    /// <remarks>
    /// A host that lays the two bars out in overlapping strips sets this to the cross bar's thickness plus inset so
    /// the track stops before the corner. A host that gives each bar a non-overlapping slot leaves it at zero.
    /// </remarks>
    public static readonly DependencyProperty ReserveCornerSizeProperty = DependencyProperty.Register(
        nameof(ReserveCornerSize), typeof(double), typeof(ScrollBar),
        new PropertyMetadata(0d) { AffectsRender = true });

    /// <summary>The track brush; unset uses the theme's alternate surface.</summary>
    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(XamlBrush), typeof(ScrollBar),
        new PropertyMetadata(null) { AffectsRender = true });

    /// <summary>The thumb brush; unset uses the theme scrollbar thumb.</summary>
    public static readonly DependencyProperty ThumbBrushProperty = DependencyProperty.Register(
        nameof(ThumbBrush), typeof(XamlBrush), typeof(ScrollBar),
        new PropertyMetadata(null) { AffectsRender = true });

    /// <summary>The hovered or dragged thumb brush; unset uses the theme hover thumb.</summary>
    public static readonly DependencyProperty ThumbHoverBrushProperty = DependencyProperty.Register(
        nameof(ThumbHoverBrush), typeof(XamlBrush), typeof(ScrollBar),
        new PropertyMetadata(null) { AffectsRender = true });

    /// <summary>The thumb and track corner radius; unset uses the theme scrollbar thumb radius.</summary>
    public static readonly DependencyProperty ThumbRadiusProperty = DependencyProperty.Register(
        nameof(ThumbRadius), typeof(float), typeof(ScrollBar),
        new PropertyMetadata(3f) { AffectsRender = true });

    private VisualControlTemplate? _styleTemplate;
    private VisualControlTemplate? _appliedTemplate;
    private VisualElement? _templateRoot;
    private VisualTemplateTriggerApplication? _templateTriggers;
    private bool _dragging;
    private bool? _templateOwnsThumb;
    private bool _hover;
    private float _dragStartAxis;
    private double _dragStartValue;
    private System.Windows.Forms.Timer? _repeatTimer;
    private bool _repeatIncreases;
    private bool _repeatSmall;
    private readonly GraphicsPath _arrowPath = new();
    private readonly PointF[] _arrowPoints = new PointF[3];
    private readonly GraphicsPath _thumbPath = new();

    /// <summary>Creates a focusable vertical bar.</summary>
    public ScrollBar()
    {
        IsHitTestVisible = true;
        Focusable = true;
        Padding = XamlThickness.Empty;
        SetThemeMetric(TrackBrushProperty, static palette => new SolidColorBrush(palette.SurfaceAlt));
        SetThemeMetric(ThumbBrushProperty, static palette => new SolidColorBrush(palette.ScrollBarThumb));
        SetThemeMetric(ThumbHoverBrushProperty, static palette => new SolidColorBrush(palette.ScrollBarThumbHover));
        SetThemeMetric(ThumbRadiusProperty, static palette => palette.ScrollBarThumbRadius);

        // 预览先于目标部件自己的按下处理；模板里的重复按钮即使是 Button，也拿不到这一笔。
        PreviewPointerPressed += OnPreviewPointerPressed;
    }

    /// <summary>Raised after <see cref="Value"/> changes, whether from user input, a template or a binding.</summary>
    public event EventHandler? ValueChanged;

    /// <summary>Raised when user input asks for a new offset.</summary>
    public event EventHandler<ScrollBarScrollEventArgs>? Scroll;

    /// <summary>Whether the bar runs vertically (default) or horizontally.</summary>
    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty)!;
        set => SetValue(OrientationProperty, value);
    }

    /// <summary>The lowest value.</summary>
    public double Minimum
    {
        get => (double)GetValue(MinimumProperty)!;
        set => SetValue(MinimumProperty, value);
    }

    /// <summary>The largest value the bar can reach.</summary>
    public double Maximum
    {
        get => (double)GetValue(MaximumProperty)!;
        set => SetValue(MaximumProperty, value);
    }

    /// <summary>The current scroll offset, clamped between <see cref="Minimum"/> and <see cref="Maximum"/>.</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty)!;
        set => SetValue(ValueProperty, ClampValue(value));
    }

    /// <summary>The visible length of the scrolled content, which sizes the thumb.</summary>
    public double ViewportSize
    {
        get => (double)GetValue(ViewportSizeProperty)!;
        set => SetValue(ViewportSizeProperty, value);
    }

    /// <summary>The distance an arrow key or a small step moves <see cref="Value"/>.</summary>
    public double SmallChange
    {
        get => (double)GetValue(SmallChangeProperty)!;
        set => SetValue(SmallChangeProperty, value);
    }

    /// <summary>The distance a track press or a page key moves <see cref="Value"/>.</summary>
    public double LargeChange
    {
        get => (double)GetValue(LargeChangeProperty)!;
        set => SetValue(LargeChangeProperty, value);
    }

    /// <summary>A template applied directly to this bar, or <see langword="null"/> to use the style's template.</summary>
    public VisualControlTemplate? Template
    {
        get => (VisualControlTemplate?)GetValue(TemplateProperty);
        set => SetValue(TemplateProperty, value);
    }

    /// <summary>How much of the far end of the track a crossing scroll bar occupies.</summary>
    public double ReserveCornerSize
    {
        get => (double)GetValue(ReserveCornerSizeProperty)!;
        set => SetValue(ReserveCornerSizeProperty, value);
    }

    /// <summary>The track brush; unset uses the theme's alternate surface.</summary>
    public XamlBrush? TrackBrush
    {
        get => (XamlBrush?)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    /// <summary>The thumb brush; unset uses the theme scrollbar thumb.</summary>
    public XamlBrush? ThumbBrush
    {
        get => (XamlBrush?)GetValue(ThumbBrushProperty);
        set => SetValue(ThumbBrushProperty, value);
    }

    /// <summary>The hovered or dragged thumb brush; unset uses the theme hover thumb.</summary>
    public XamlBrush? ThumbHoverBrush
    {
        get => (XamlBrush?)GetValue(ThumbHoverBrushProperty);
        set => SetValue(ThumbHoverBrushProperty, value);
    }

    /// <summary>The thumb and track corner radius; unset uses the theme scrollbar thumb radius.</summary>
    public float ThumbRadius
    {
        get => (float)GetValue(ThumbRadiusProperty)!;
        set => SetValue(ThumbRadiusProperty, value);
    }

    /// <summary>The root of the applied template, or <see langword="null"/> when none is applied.</summary>
    public VisualElement? TemplateRoot => _templateRoot;

    /// <summary>Returns whether <paramref name="localPoint"/> lies on this bar's track.</summary>
    /// <param name="localPoint">A point in this bar's local coordinates.</param>
    public bool IsOverTrack(PointF localPoint) => HitTestContent(localPoint);

    // 样式带 Template 时由 VisualStyleApplication 回调；与 ContentControl 走同一套应用流程。
    internal override void ApplyStyleTemplate(VisualControlTemplate? template)
    {
        _styleTemplate = template;
        UpdateTemplate();
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        var padding = Padding;
        var innerWidth = Math.Max(0, availableSize.Width - (int)Math.Ceiling(padding.Horizontal));
        var innerHeight = Math.Max(0, availableSize.Height - (int)Math.Ceiling(padding.Vertical));

        // 模板子树必须先量，否则里面的面板拿不到子项尺寸；外层仍按默认条宽排版。
        var templated = _templateRoot?.Measure(new Size(innerWidth, innerHeight)) ?? Size.Empty;

        var defaultCross = (int)Math.Ceiling(BarThickness + (2f * BarInset));
        var mainAvailable = Orientation == Orientation.Vertical ? innerHeight : innerWidth;
        var main = mainAvailable > 0 && mainAvailable < int.MaxValue / 2 ? mainAvailable : 120;

        if (Orientation == Orientation.Vertical)
        {
            return new Size(
                Math.Max(defaultCross, templated.Width) + (int)Math.Ceiling(padding.Horizontal),
                main + (int)Math.Ceiling(padding.Vertical));
        }

        return new Size(
            main + (int)Math.Ceiling(padding.Horizontal),
            Math.Max(defaultCross, templated.Height) + (int)Math.Ceiling(padding.Vertical));
    }

    /// <inheritdoc />
    protected override void ArrangeOverride(Size finalSize)
    {
        if (_templateRoot is null)
        {
            return;
        }

        var padding = Padding;
        _templateRoot.Arrange(new RectangleF(
            (int)Math.Ceiling(padding.Left),
            (int)Math.Ceiling(padding.Top),
            Math.Max(0f, finalSize.Width - (float)padding.Horizontal),
            Math.Max(0f, finalSize.Height - (float)padding.Vertical)));

        // 模板带 PART_Track 且已经给拇指排出了非空矩形时，拇指位置归模板自己的布局；只有模板没管它才回退到手算。
        if (GetTemplateChild<VisualElement>("PART_Thumb") is not { } thumb)
        {
            return;
        }

        if (GetTemplateChild<VisualElement>("PART_Track") is not null)
        {
            // 第一次排版决定这个模板是否自己给拇指排了非空矩形；之后 Value 重排时不能再把
            // 上一次自动摆放的结果误当成模板布局。
            _templateOwnsThumb ??= thumb.Bounds.Width > 0f && thumb.Bounds.Height > 0f;
            if (_templateOwnsThumb == true)
            {
                return;
            }
        }
        else
        {
            _templateOwnsThumb = null;
        }

        // 拇指由滚动条摆放，不受模板自己的面板排版支配；换算到它的直接父级坐标再 Arrange。
        var origin = ParentOrigin(thumb);
        var thumbRect = GetThumbRect(GetTrackRect());
        thumb.Arrange(new RectangleF(
            thumbRect.X - origin.X,
            thumbRect.Y - origin.Y,
            thumbRect.Width,
            thumbRect.Height));
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (ReferenceEquals(e.Property, TemplateProperty))
        {
            _templateOwnsThumb = null;
            UpdateTemplate();
        }
        else if (ReferenceEquals(e.Property, ValueProperty))
        {
            // 绑定或模板写入绕过 CLR setter，这里再裁一次；只有生效值真的变了才发事件。
            var clamped = ClampValue(Value);
            if (clamped != Value)
            {
                SetValue(ValueProperty, clamped);
                return;
            }

            ValueChanged?.Invoke(this, EventArgs.Empty);

            // 默认拇指是画出来的，重画自身条带即可；模板拇指是子元素，需要重排才能跟着 Value 走。
            if (HasTemplatedThumb)
            {
                InvalidateArrange();
                _templateRoot?.InvalidateArrange();
            }
        }
        else if (ReferenceEquals(e.Property, MinimumProperty)
                 || ReferenceEquals(e.Property, MaximumProperty))
        {
            CoerceValue();
            if (HasTemplatedThumb)
            {
                InvalidateArrange();
                _templateRoot?.InvalidateArrange();
            }
        }
        else if (ReferenceEquals(e.Property, ViewportSizeProperty) && HasTemplatedThumb)
        {
            InvalidateArrange();
            _templateRoot?.InvalidateArrange();
        }
        else if (ReferenceEquals(e.Property, IsEnabledProperty) && !IsEnabled)
        {
            // 禁用时立即收手，不等下一次 tick。
            StopRepeat();
        }
    }

    /// <inheritdoc />
    protected override void RenderChildren(Graphics graphics)
    {
        base.RenderChildren(graphics);
        DrawDefaultArrows(graphics);
        DrawDefaultThumb(graphics);
    }

    /// <inheritdoc />
    protected override bool HitTestContent(PointF point)
        => IsHitTestVisible
           && (UsesDefaultChrome ? Inflate(GetDefaultBodyRect()) : Inflate(GetTrackRect())).Contains(point);

    /// <inheritdoc />
    protected override void OnPointerEntered(VisualPointerEventArgs args)
        => UpdateHover(args.GetPosition(this));

    /// <inheritdoc />
    protected override void OnPointerExited(VisualPointerEventArgs args)
    {
        // 指针离开条带（即使仍被捕获）就不再连发。
        StopRepeat();
        if (!_dragging)
        {
            SetHover(false);
        }
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(VisualPointerEventArgs args)
    {
        if (!IsEnabled || args.Button != MouseButtons.Left)
        {
            return;
        }

        var point = args.GetPosition(this);
        Focus();
        UpdateHover(point);

        // 轨道与重复按钮已由预览阶段接管，能走到这里的只剩拇指。
        if (!Inflate(GetThumbRect(GetTrackRect())).Contains(point))
        {
            return;
        }

        BeginDrag(point);
        args.Handled = true;
    }

    // 预览比模板部件自己的 OnPointerPressed 先到，在这里接管翻页，部件就不会再处理同一笔。
    private void OnPreviewPointerPressed(object? sender, VisualPointerEventArgs args)
    {
        if (!IsEnabled || args.Button != MouseButtons.Left)
        {
            return;
        }

        var point = args.GetPosition(this);

        if (UsesDefaultChrome)
        {
            if (GetArrowButtonRect(increase: false).Contains(point))
            {
                BeginLinePress(point, increase: false);
                args.Handled = true;
                return;
            }

            if (GetArrowButtonRect(increase: true).Contains(point))
            {
                BeginLinePress(point, increase: true);
                args.Handled = true;
                return;
            }
        }

        var thumb = GetThumbRect(GetTrackRect());

        // 拇指按下仍走 OnPointerPressed 的拖动路径。
        if (Inflate(thumb).Contains(point))
        {
            return;
        }

        if (HitRepeatButton("PART_DecreaseRepeatButton", point))
        {
            BeginPagePress(point, increase: false);
            args.Handled = true;
            return;
        }

        if (HitRepeatButton("PART_IncreaseRepeatButton", point))
        {
            BeginPagePress(point, increase: true);
            args.Handled = true;
            return;
        }

        if (!Inflate(GetDefaultBodyRect()).Contains(point) && !Inflate(GetTrackRect()).Contains(point))
        {
            return;
        }

        BeginTrackPress(point);
        args.Handled = true;
    }

    // 两端箭头按 SmallChange 走一小步并连发；只有值真的移动才启动连发。
    private void BeginLinePress(PointF point, bool increase)
    {
        Focus();
        UpdateHover(point);
        if (StepOnce(increase, small: true))
        {
            StartRepeat(increase, small: true);
        }
    }

    // 模板重复按钮保持按页连发。
    private void BeginPagePress(PointF point, bool increase)
    {
        Focus();
        UpdateHover(point);
        if (StepOnce(increase, small: false))
        {
            StartRepeat(increase, small: false);
        }
    }

    // 轨道按下把拇指中心跳到按下点，并沿同一笔手势继续拖动。
    private void BeginTrackPress(PointF point)
    {
        Focus();
        UpdateHover(point);
        var track = GetTrackRect();
        var thumb = GetThumbRect(track);
        var travel = LengthOf(track) - LengthOf(thumb);
        var range = EffectiveMaximum - EffectiveMinimum;
        if (travel <= 0.5f || range <= 0d)
        {
            return;
        }

        var axis = AxisOf(point) - StartOf(track);
        var target = EffectiveMinimum + ((axis - (LengthOf(thumb) / 2f)) * range / travel);
        ScrollTo(target, ScrollBarScrollEventType.ThumbTrack);
        BeginDrag(point);
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(VisualPointerEventArgs args)
    {
        var point = args.GetPosition(this);
        UpdateHover(point);

        if (!_dragging)
        {
            return;
        }

        var track = GetTrackRect();
        var thumb = GetThumbRect(track);
        var travel = LengthOf(track) - LengthOf(thumb);
        var range = EffectiveMaximum - EffectiveMinimum;
        if (travel > 0.5f && range > 0d)
        {
            var delta = AxisOf(point) - _dragStartAxis;
            ScrollTo(_dragStartValue + (delta * range / travel), ScrollBarScrollEventType.ThumbTrack);
        }

        args.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(VisualPointerEventArgs args)
    {
        // 松开就停连发，不留活着的定时器。
        StopRepeat();

        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        UpdateHover(args.GetPosition(this));

        // 拖动中移出条带时 OnPointerMoved 已把悬停态清空，这里 UpdateHover 不再请求重画；
        // 拇指要回到常态必须自己失效，否则松开后画面停在拖动时的高亮上。
        InvalidateVisual();
        args.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnKeyDown(VisualKeyEventArgs args)
    {
        switch (args.KeyCode)
        {
            case Keys.PageUp:
                ScrollTo(Value - PageStep, ScrollBarScrollEventType.LargeDecrement);
                args.Handled = true;
                break;
            case Keys.PageDown:
                ScrollTo(Value + PageStep, ScrollBarScrollEventType.LargeIncrement);
                args.Handled = true;
                break;
            case Keys.Home:
                ScrollTo(EffectiveMinimum, ScrollBarScrollEventType.First);
                args.Handled = true;
                break;
            case Keys.End:
                ScrollTo(EffectiveMaximum, ScrollBarScrollEventType.Last);
                args.Handled = true;
                break;
            case Keys.Up:
            case Keys.Left:
                ScrollTo(Value - SmallStep, ScrollBarScrollEventType.SmallDecrement);
                args.Handled = true;
                break;
            case Keys.Down:
            case Keys.Right:
                ScrollTo(Value + SmallStep, ScrollBarScrollEventType.SmallIncrement);
                args.Handled = true;
                break;
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopRepeat();
            RemoveTemplate();
            _arrowPath.Dispose();
            _thumbPath.Dispose();
        }

        base.Dispose(disposing);
    }

    private void DrawDefaultArrows(Graphics graphics)
    {
        if (!UsesDefaultChrome)
        {
            return;
        }

        var theme = Theme.Current;
        var brush = _hover ? ThumbHoverBrush : ThumbBrush;
        var fallback = ThumbColor(theme, _hover);
        DrawArrow(graphics, GetArrowButtonRect(increase: false), increase: false, brush, fallback);
        DrawArrow(graphics, GetArrowButtonRect(increase: true), increase: true, brush, fallback);
    }

    private void DrawArrow(Graphics graphics, RectangleF button, bool increase, XamlBrush? brush, Color fallback)
    {
        if (button.Width < 4f || button.Height < 4f)
        {
            return;
        }

        var cross = Orientation == Orientation.Vertical ? button.Width : button.Height;
        var glyph = Math.Max(3f, Math.Min(6f, cross - 4f));
        var half = glyph / 2f;
        var cx = button.X + (button.Width / 2f);
        var cy = button.Y + (button.Height / 2f);
        var points = _arrowPoints;
        if (Orientation == Orientation.Vertical)
        {
            var tall = glyph * 0.7f;
            if (increase)
            {
                points[0] = new PointF(cx, cy + (tall / 2f));
                points[1] = new PointF(cx - half, cy - (tall / 2f));
                points[2] = new PointF(cx + half, cy - (tall / 2f));
            }
            else
            {
                points[0] = new PointF(cx, cy - (tall / 2f));
                points[1] = new PointF(cx - half, cy + (tall / 2f));
                points[2] = new PointF(cx + half, cy + (tall / 2f));
            }
        }
        else
        {
            var wide = glyph * 0.7f;
            if (increase)
            {
                points[0] = new PointF(cx + (wide / 2f), cy);
                points[1] = new PointF(cx - (wide / 2f), cy - half);
                points[2] = new PointF(cx - (wide / 2f), cy + half);
            }
            else
            {
                points[0] = new PointF(cx - (wide / 2f), cy);
                points[1] = new PointF(cx + (wide / 2f), cy - half);
                points[2] = new PointF(cx + (wide / 2f), cy + half);
            }
        }

        _arrowPath.Reset();
        _arrowPath.AddPolygon(points);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (brush is not null)
        {
            brush.FillPath(graphics, _arrowPath);
        }
        else
        {
            XamlDrawing.FillPath(graphics, fallback, _arrowPath);
        }
    }

    // 默认拇指画在子项之上：模板只提供了轨道、没提供拇指时，回退的拇指不能被模板根盖住。
    private void DrawDefaultThumb(Graphics graphics)
    {
        if (HasTemplatedThumb)
        {
            return;
        }

        var thumb = GetThumbRect(GetTrackRect());
        if (thumb.Width <= 0f || thumb.Height <= 0f)
        {
            return;
        }

        var theme = Theme.Current;
        var brush = _dragging || _hover ? ThumbHoverBrush : ThumbBrush;
        _thumbPath.Reset();
        XamlDrawing.AppendRoundedRectangle(_thumbPath, thumb, ThumbRadius, ThumbRadius);
        if (brush is not null)
        {
            brush.FillPath(graphics, _thumbPath);
        }
        else
        {
            XamlDrawing.FillPath(graphics, ThumbColor(theme, _dragging || _hover), _thumbPath);
        }
    }

    private static Color ThumbColor(ThemePalette theme, bool highlighted)
        => highlighted ? theme.ScrollBarThumbHover : theme.ScrollBarThumb;

    private bool HasTemplatedThumb
        => _templateRoot is not null && GetTemplateChild<VisualElement>("PART_Thumb") is not null;

    private bool HasTemplateRepeatButtons
        => _templateRoot is not null
           && (GetTemplateChild<VisualElement>("PART_DecreaseRepeatButton") is not null
               || GetTemplateChild<VisualElement>("PART_IncreaseRepeatButton") is not null);

    // 没有自定义拇指/重复按钮时走默认 chrome：两端箭头、按按下点定位的轨道和自动画的拇指。
    private bool UsesDefaultChrome => !HasTemplatedThumb && !HasTemplateRepeatButtons;

    private bool HitRepeatButton(string name, PointF point)
    {
        if (GetTemplateChild<VisualElement>(name) is not { } button)
        {
            return false;
        }

        return Inflate(ToScrollBarCoordinates(button)).Contains(point);
    }

    private RectangleF GetTrackRect()
    {
        if (!UsesDefaultChrome
            && _templateRoot is not null
            && GetTemplateChild<VisualElement>("PART_Track") is { } track)
        {
            var local = ToScrollBarCoordinates(track);
            if (local.Width > 0f && local.Height > 0f)
            {
                // 预留角不属于轨道：模板轨道铺满整条时，命中和拇指仍止于默认轨道末端。
                return ClipReservedCorner(local);
            }
        }

        return GetDefaultTrackRect(reserveArrows: UsesDefaultChrome);
    }

    private RectangleF ClipReservedCorner(RectangleF track)
    {
        var reserve = (float)Math.Max(0d, ReserveCornerSize);
        if (reserve <= 0f)
        {
            return track;
        }

        if (Orientation == Orientation.Vertical)
        {
            var maxBottom = Math.Max(track.Top, Bounds.Height - (float)Padding.Bottom - reserve);
            track.Height = Math.Min(track.Height, Math.Max(0f, maxBottom - track.Top));
        }
        else
        {
            var maxRight = Math.Max(track.Left, Bounds.Width - (float)Padding.Right - reserve);
            track.Width = Math.Min(track.Width, Math.Max(0f, maxRight - track.Left));
        }

        return track;
    }

    private RectangleF GetDefaultBodyRect()
    {
        var padding = Padding;
        var left = (float)padding.Left;
        var top = (float)padding.Top;
        var width = Math.Max(0f, Bounds.Width - left - (float)padding.Right);
        var height = Math.Max(0f, Bounds.Height - top - (float)padding.Bottom);
        var reserve = (float)Math.Max(0d, ReserveCornerSize);
        if (reserve > 0f)
        {
            if (Orientation == Orientation.Vertical)
            {
                height = Math.Max(0f, height - reserve);
            }
            else
            {
                width = Math.Max(0f, width - reserve);
            }
        }

        return new RectangleF(left, top, width, height);
    }

    private RectangleF GetDefaultTrackRect(bool reserveArrows)
    {
        var body = GetDefaultBodyRect();
        var slotCross = Orientation == Orientation.Vertical ? body.Width : body.Height;
        var thickness = Math.Min(BarThickness, slotCross);
        var inset = Math.Min(BarInset, Math.Max(0f, (slotCross - thickness) / 2f));
        var crossStart = (Orientation == Orientation.Vertical ? body.X : body.Y) + inset;
        var bodyLength = LengthOf(body);
        var arrows = reserveArrows ? Math.Min(ArrowButtonLength, bodyLength / 2f) : 0f;
        var start = StartOf(body) + arrows;
        var length = Math.Max(0f, bodyLength - (2f * arrows));
        return Orientation == Orientation.Vertical
            ? new RectangleF(crossStart, start, thickness, length)
            : new RectangleF(start, crossStart, length, thickness);
    }

    private RectangleF GetArrowButtonRect(bool increase)
    {
        var body = GetDefaultBodyRect();
        var arrow = Math.Min(ArrowButtonLength, LengthOf(body) / 2f);
        if (Orientation == Orientation.Vertical)
        {
            return new RectangleF(body.X, increase ? body.Bottom - arrow : body.Y, body.Width, arrow);
        }

        return new RectangleF(increase ? body.Right - arrow : body.X, body.Y, arrow, body.Height);
    }

    private RectangleF GetThumbRect(RectangleF track)
    {
        var trackLength = LengthOf(track);
        if (trackLength <= 0f)
        {
            return RectangleF.Empty;
        }

        var thumbLength = Math.Min(trackLength, Math.Max(MinThumbLength, trackLength * ThumbRatio()));
        var range = EffectiveMaximum - EffectiveMinimum;
        var fraction = range <= 0d ? 0d : XamlMath.Clamp((Value - EffectiveMinimum) / range, 0d, 1d);
        var travel = Math.Max(0f, trackLength - thumbLength);
        var start = StartOf(track) + (float)(fraction * travel);

        return Orientation == Orientation.Vertical
            ? new RectangleF(track.X, start, track.Width, thumbLength)
            : new RectangleF(start, track.Y, thumbLength, track.Height);
    }

    // 与 WPF Track 同一公式：thumb = trackLength * ViewportSize / (Maximum - Minimum + ViewportSize)。
    // 视口未知（0）时按整条轨道画，表示没有可滚动的余量。
    private float ThumbRatio()
    {
        var range = Math.Max(0d, EffectiveMaximum - EffectiveMinimum);
        var viewport = XamlMath.IsFinite(ViewportSize) ? Math.Max(0d, ViewportSize) : 0d;
        if (viewport <= 0d)
        {
            return 1f;
        }

        var total = range + viewport;
        return total <= 0d ? 1f : (float)XamlMath.Clamp(viewport / total, 0d, 1d);
    }

    private double EffectiveMinimum
        => XamlMath.IsFinite(Minimum) ? Minimum : 0d;

    private double EffectiveMaximum
        => XamlMath.IsFinite(Maximum) ? Math.Max(EffectiveMinimum, Maximum) : EffectiveMinimum;

    private double PageStep
        => LargeChange > 0d ? LargeChange : ViewportSize > 0d ? ViewportSize : 1d;

    private double SmallStep
        => SmallChange > 0d ? SmallChange : 1d;

    private double ClampValue(double value)
        => XamlMath.IsFinite(value)
            ? XamlMath.Clamp(value, EffectiveMinimum, EffectiveMaximum)
            : EffectiveMinimum;

    private void CoerceValue()
    {
        var clamped = ClampValue(Value);
        if (clamped == Value)
        {
            return;
        }

        SetValue(ValueProperty, clamped);
    }

    private void ScrollTo(double value, ScrollBarScrollEventType eventType)
    {
        var clamped = ClampValue(value);
        if (clamped == Value)
        {
            return;
        }

        SetValue(ValueProperty, clamped);
        Scroll?.Invoke(this, new ScrollBarScrollEventArgs(clamped, eventType));
    }

    private void BeginDrag(PointF point)
    {
        _dragging = true;
        _dragStartAxis = AxisOf(point);
        _dragStartValue = Value;
        InvalidateVisual();
    }

    // 走一步并报告是否真的移动；停在边界时 ScrollTo 是空操作。
    private bool StepOnce(bool increase, bool small)
    {
        var before = Value;
        var step = small ? SmallStep : PageStep;
        var eventType = small
            ? (increase ? ScrollBarScrollEventType.SmallIncrement : ScrollBarScrollEventType.SmallDecrement)
            : (increase ? ScrollBarScrollEventType.LargeIncrement : ScrollBarScrollEventType.LargeDecrement);
        ScrollTo(Value + (increase ? step : -step), eventType);
        return Value != before;
    }

    private void StartRepeat(bool increase, bool small)
    {
        StopRepeat();
        _repeatIncreases = increase;
        _repeatSmall = small;
        _repeatTimer = new System.Windows.Forms.Timer { Interval = RepeatStartDelayMilliseconds };
        _repeatTimer.Tick += OnRepeatTick;
        _repeatTimer.Start();
    }

    private void OnRepeatTick(object? sender, EventArgs e)
    {
        // 首次 tick 已过初始延迟，此后按连发间隔。
        if (_repeatTimer is { } timer)
        {
            timer.Interval = RepeatIntervalMilliseconds;
        }

        RepeatOnce();
    }

    // 测试用：立刻执行一次连发翻页，免去等待初始延迟。
    internal bool RepeatPageForTest() => RepeatOnce();

    // 连发是否仍在运行；测试据此确认释放、禁用或换模板后定时器已经停掉。
    internal bool IsRepeatActive => _repeatTimer is not null;

    private bool RepeatOnce()
    {
        if (_repeatTimer is null)
        {
            return false;
        }

        if (!IsEnabled)
        {
            StopRepeat();
            return false;
        }

        if (!StepOnce(_repeatIncreases, _repeatSmall))
        {
            // 已到边界：继续按住也产生不了新值。
            StopRepeat();
            return false;
        }

        return true;
    }

    private void StopRepeat()
    {
        if (_repeatTimer is not { } timer)
        {
            return;
        }

        timer.Tick -= OnRepeatTick;
        timer.Stop();
        timer.Dispose();
        _repeatTimer = null;
    }

    private void UpdateHover(PointF point) => SetHover(HitTestContent(point));

    private void SetHover(bool hover)
    {
        if (_hover == hover)
        {
            return;
        }

        _hover = hover;
        InvalidateVisual();
    }

    private float AxisOf(PointF point)
        => Orientation == Orientation.Vertical ? point.Y : point.X;

    private float StartOf(RectangleF rect)
        => Orientation == Orientation.Vertical ? rect.Top : rect.Left;

    private float LengthOf(RectangleF rect)
        => Orientation == Orientation.Vertical ? rect.Height : rect.Width;

    private static RectangleF Inflate(RectangleF rect)
    {
        rect.Inflate(BarHitPadding, BarHitPadding);
        return rect;
    }

    // 把某个后代的 Bounds 累加到本控件坐标系；模板把部件嵌在面板里时也能算出正确位置。
    private RectangleF ToScrollBarCoordinates(VisualElement element)
    {
        var x = element.Bounds.X;
        var y = element.Bounds.Y;
        for (var current = element.ParentElement; current is not null && !ReferenceEquals(current, this); current = current.ParentElement)
        {
            x += current.Bounds.X;
            y += current.Bounds.Y;
        }

        return new RectangleF(x, y, element.Bounds.Width, element.Bounds.Height);
    }

    private PointF ParentOrigin(VisualElement element)
    {
        var origin = PointF.Empty;
        for (var current = element.ParentElement; current is not null && !ReferenceEquals(current, this); current = current.ParentElement)
        {
            origin.X += current.Bounds.X;
            origin.Y += current.Bounds.Y;
        }

        return origin;
    }

    private void UpdateTemplate()
    {
        var effective = Template ?? _styleTemplate;
        if (ReferenceEquals(effective, _appliedTemplate))
        {
            return;
        }

        RemoveTemplate();
        _appliedTemplate = effective;
        if (effective is null)
        {
            InvalidateMeasure();
            InvalidateVisual();
            return;
        }

        var instance = effective.CreateContent(this);
        _templateRoot = instance.Root;
        SetTemplateScope(instance.Scope);
        Add(instance.Root);
        _templateTriggers = new VisualTemplateTriggerApplication(this, instance.Scope, effective.Triggers);
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void RemoveTemplate()
    {
        // 换模板（含释放）时连发必须停，否则旧定时器仍会驱动本控件。
        StopRepeat();
        _templateTriggers?.Dispose();
        _templateTriggers = null;
        SetTemplateScope(null);

        if (_templateRoot is not null)
        {
            if (Children.Contains(_templateRoot))
            {
                RemoveChild(_templateRoot);
            }

            _templateRoot.Dispose();
            _templateRoot = null;
        }
    }
}

/// <summary>How a <see cref="ScrollBar"/> arrived at a new offset.</summary>
public enum ScrollBarScrollEventType
{
    /// <summary>An arrow key or another small step decreased the value.</summary>
    SmallDecrement,

    /// <summary>An arrow key or another small step increased the value.</summary>
    SmallIncrement,

    /// <summary>A track press or page key decreased the value.</summary>
    LargeDecrement,

    /// <summary>A track press or page key increased the value.</summary>
    LargeIncrement,

    /// <summary>The thumb was dragged.</summary>
    ThumbTrack,

    /// <summary>The value jumped to its first position.</summary>
    First,

    /// <summary>The value jumped to its last position.</summary>
    Last,
}

/// <summary>Carries the offset a user input asked a <see cref="ScrollBar"/> to show.</summary>
public sealed class ScrollBarScrollEventArgs : EventArgs
{
    internal ScrollBarScrollEventArgs(double newValue, ScrollBarScrollEventType scrollEventType)
    {
        NewValue = newValue;
        ScrollEventType = scrollEventType;
    }

    /// <summary>The requested offset after clamping.</summary>
    public double NewValue { get; }

    /// <summary>The gesture that produced the request.</summary>
    public ScrollBarScrollEventType ScrollEventType { get; }
}
