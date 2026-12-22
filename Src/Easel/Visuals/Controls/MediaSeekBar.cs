using System.Drawing;
using System.Windows.Forms;
using Easel.Visuals;

namespace Easel.Visuals.Controls;

/// <summary>A media seek bar with a track, a filled portion and a thumb.</summary>
/// <remarks>
/// <para>
/// The control arranges <c>PART_Track</c>, <c>PART_Fill</c>, <c>PART_Thumb</c> and the optional
/// <c>PART_FocusRing</c> from its template. It owns the pointer interaction: pressing starts a seek, moving raises
/// <see cref="ValueChanged"/> for preview, and releasing raises <see cref="SeekCompleted"/>. A move without the left
/// button held (the host lost pointer capture, so the release never arrived) completes the seek instead of dragging.
/// </para>
/// <para>
/// The default theme style draws the parts with the active palette; a custom style may replace it.
/// </para>
/// </remarks>
public class MediaSeekBar : TemplatedControl
{
    private VisualElement? _trackPart;
    private VisualElement? _fillPart;
    private VisualElement? _thumbPart;
    private VisualElement? _focusRingPart;
    private RectangleF _trackRect;
    private bool _trackValid;
    private bool _partsResolved;
    private bool _dragging;

    /// <summary>The lowest value.</summary>
    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(MediaSeekBar),
        new PropertyMetadata(0d) { AffectsRender = false });

    /// <summary>The highest value.</summary>
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(MediaSeekBar),
        new PropertyMetadata(100d) { AffectsRender = false });

    /// <summary>The current value, coerced into the range.</summary>
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(MediaSeekBar),
        new PropertyMetadata(0d, null, static (target, value) => Clamp(value is double current ? current : 0d, ((MediaSeekBar)target).Minimum, ((MediaSeekBar)target).Maximum))
        {
            // 部件是子元素，改 Value 只重排它们；没有这一帧失效，暂停（没有视频帧驱动重画）时拇指不动。
            AffectsRender = true,
        });

    /// <summary>The diameter of the thumb, in device-independent pixels.</summary>
    public static readonly DependencyProperty ThumbSizeProperty = DependencyProperty.Register(
        nameof(ThumbSize), typeof(double), typeof(MediaSeekBar),
        new PropertyMetadata(12d) { AffectsRender = false });

    /// <summary>The height of the track, in device-independent pixels.</summary>
    public static readonly DependencyProperty TrackHeightProperty = DependencyProperty.Register(
        nameof(TrackHeight), typeof(double), typeof(MediaSeekBar),
        new PropertyMetadata(4d) { AffectsRender = false });

    /// <summary>Creates a focusable, hit-testable seek bar.</summary>
    public MediaSeekBar()
    {
        Focusable = true;
        IsHitTestVisible = true;
        Cursor = Cursors.Hand;
        MinHeight = 20d;
    }

    /// <summary>Raised after <see cref="Value"/> changes.</summary>
    public event EventHandler? ValueChanged;

    /// <summary>Raised when a pointer press starts a seek.</summary>
    public event EventHandler? SeekStarted;

    /// <summary>Raised when the pointer releases and the seek is complete.</summary>
    public event EventHandler? SeekCompleted;

    /// <summary>The lowest value.</summary>
    public double Minimum
    {
        get => (double)GetValue(MinimumProperty)!;
        set => SetValue(MinimumProperty, value);
    }

    /// <summary>The highest value.</summary>
    public double Maximum
    {
        get => (double)GetValue(MaximumProperty)!;
        set => SetValue(MaximumProperty, value);
    }

    /// <summary>The current value, clamped between <see cref="Minimum"/> and <see cref="Maximum"/>.</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty)!;
        set => SetValue(ValueProperty, value);
    }

    /// <summary>The diameter of the thumb, in device-independent pixels.</summary>
    public double ThumbSize
    {
        get => (double)GetValue(ThumbSizeProperty)!;
        set => SetValue(ThumbSizeProperty, value);
    }

    /// <summary>The height of the track, in device-independent pixels.</summary>
    public double TrackHeight
    {
        get => (double)GetValue(TrackHeightProperty)!;
        set => SetValue(TrackHeightProperty, value);
    }

    /// <summary>Whether the pointer is currently dragging the thumb or track.</summary>
    public bool IsDragging => _dragging;

    private double Fraction => RangeParts.FractionOf(Value, Minimum, Maximum);

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        var templated = IsTemplated ? MeasureTemplate(availableSize) : Size.Empty;
        var width = availableSize.Width > 0 ? availableSize.Width : 160;
        var height = Math.Max(
            (int)Math.Ceiling(MinHeight),
            Math.Max((int)Math.Ceiling(ThumbSize + 8d), templated.Height));
        return new Size(Math.Max(width, templated.Width), height);
    }

    /// <inheritdoc />
    protected override void ArrangeOverride(Size finalSize)
    {
        base.ArrangeOverride(finalSize);
        ArrangeParts(finalSize);
    }

    /// <inheritdoc />
    protected override void OnTemplateChanged()
    {
        base.OnTemplateChanged();
        _partsResolved = false;
        ResolveParts();
        ArrangeParts(Bounds.Size);
    }

    /// <inheritdoc />
    protected override void OnTemplateChanging()
    {
        _trackPart = null;
        _fillPart = null;
        _thumbPart = null;
        _focusRingPart = null;
        _partsResolved = false;
        base.OnTemplateChanging();
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (ReferenceEquals(e.Property, ValueProperty))
        {
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }

        if (IsTemplated
            && (ReferenceEquals(e.Property, ValueProperty)
                || ReferenceEquals(e.Property, MinimumProperty)
                || ReferenceEquals(e.Property, MaximumProperty)
                || ReferenceEquals(e.Property, ThumbSizeProperty)
                || ReferenceEquals(e.Property, TrackHeightProperty)))
        {
            if (!ReferenceEquals(e.Property, ValueProperty))
            {
                var clamped = Clamp(Value, Minimum, Maximum);
                if (clamped != Value)
                {
                    Value = clamped;
                }
            }

            ArrangeParts(Bounds.Size, refreshTrack: !ReferenceEquals(e.Property, ValueProperty));
        }
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(VisualPointerEventArgs args)
    {
        base.OnPointerPressed(args);
        if (!IsEnabled || args.Button != MouseButtons.Left)
        {
            return;
        }

        _dragging = true;
        SeekStarted?.Invoke(this, EventArgs.Empty);
        SetFromX(args.GetPosition(this).X);
        args.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(VisualPointerEventArgs args)
    {
        base.OnPointerMoved(args);
        if (!_dragging)
        {
            return;
        }

        // 捕获被夺走时收不到 Released；没有按下的移动必须结束拖动，不能把悬停当成继续拖。
        if ((args.Buttons & MouseButtons.Left) == 0)
        {
            _dragging = false;
            SeekCompleted?.Invoke(this, EventArgs.Empty);
            args.Handled = true;
            return;
        }

        SetFromX(args.GetPosition(this).X);
        args.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(VisualPointerEventArgs args)
    {
        base.OnPointerReleased(args);
        if (!_dragging)
        {
            return;
        }

        SetFromX(args.GetPosition(this).X);
        _dragging = false;
        SeekCompleted?.Invoke(this, EventArgs.Empty);
        args.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnKeyDown(VisualKeyEventArgs args)
    {
        base.OnKeyDown(args);
        var step = (Maximum - Minimum) / 100d;
        switch (args.KeyCode)
        {
            case Keys.Left:
            case Keys.Down:
                Value -= step;
                args.Handled = true;
                break;
            case Keys.Right:
            case Keys.Up:
                Value += step;
                args.Handled = true;
                break;
            case Keys.PageDown:
                Value -= step * 10d;
                args.Handled = true;
                break;
            case Keys.PageUp:
                Value += step * 10d;
                args.Handled = true;
                break;
            case Keys.Home:
                Value = Minimum;
                args.Handled = true;
                break;
            case Keys.End:
                Value = Maximum;
                args.Handled = true;
                break;
        }
    }

    private void ResolveParts()
    {
        if (_partsResolved)
        {
            return;
        }

        _partsResolved = true;
        _trackPart = GetTemplateChild<VisualElement>("PART_Track");
        _fillPart = GetTemplateChild<VisualElement>("PART_Fill");
        _thumbPart = GetTemplateChild<VisualElement>("PART_Thumb");
        _focusRingPart = GetTemplateChild<VisualElement>("PART_FocusRing");
    }

    private void ArrangeParts(SizeF size, bool refreshTrack = true)
    {
        if (!IsTemplated || size.Width <= 0f || size.Height <= 0f)
        {
            return;
        }

        ResolveParts();
        var thumbSize = (float)Math.Max(1d, ThumbSize);
        if (refreshTrack || !_trackValid)
        {
            var trackHeight = (float)Math.Max(1d, TrackHeight);
            var left = thumbSize / 2f;
            var right = Math.Max(left, size.Width - (thumbSize / 2f));
            var top = (size.Height - trackHeight) / 2f;
            _trackRect = new RectangleF(left, top, right - left, trackHeight);
            _trackValid = true;
            if (_trackPart is { } track)
            {
                RangeParts.Arrange(this, track, _trackRect);
            }
        }

        var trackLeft = _trackRect.Left;
        var trackTop = _trackRect.Top;
        var trackWidth = _trackRect.Width;
        var trackHeightValue = _trackRect.Height;
        var centerX = trackLeft + (trackWidth * (float)Fraction);
        var centerY = size.Height / 2f;
        if (_fillPart is { } fill)
        {
            RangeParts.Arrange(
                this,
                fill,
                new RectangleF(trackLeft, trackTop, Math.Max(0f, centerX - trackLeft), trackHeightValue));
        }

        if (_thumbPart is { } thumb)
        {
            RangeParts.Arrange(
                this,
                thumb,
                new RectangleF(centerX - (thumbSize / 2f), centerY - (thumbSize / 2f), thumbSize, thumbSize));
        }

        if (_focusRingPart is { } focusRing)
        {
            var ringSize = thumbSize + 6f;
            RangeParts.Arrange(
                this,
                focusRing,
                new RectangleF(centerX - (ringSize / 2f), centerY - (ringSize / 2f), ringSize, ringSize));
        }
    }

    private void SetFromX(float x)
    {
        if (!_trackValid)
        {
            ArrangeParts(Bounds.Size);
        }

        if (!_trackValid || _trackRect.Width <= 0f)
        {
            return;
        }

        var fraction = (x - _trackRect.Left) / _trackRect.Width;
        fraction = Math.Max(0f, Math.Min(1f, fraction));
        Value = Minimum + ((Maximum - Minimum) * fraction);
    }

    private static double Clamp(double value, double minimum, double maximum)
        => value < minimum ? minimum : value > maximum ? maximum : value;
}
