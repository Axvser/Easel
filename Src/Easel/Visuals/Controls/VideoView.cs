using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Easel.Visuals;
using Timer = System.Windows.Forms.Timer;

namespace Easel.Visuals.Controls;

/// <summary>An Easel visual that decodes H.264 into RGB32 frames with Media Foundation's Source Reader and paints them with GDI+.</summary>
/// <remarks>
/// <para>
/// The control paints only the video. Transport, seek, elapsed/total time and volume are a control template; the
/// default theme template declares <c>PART_Transport</c> (the floating transport bar), <c>PART_PlayPause</c>
/// (<see cref="MediaButton"/>), <c>PART_Rewind</c>/<c>PART_Forward</c> (<see cref="MediaButton"/>, optional),
/// <c>PART_Seek</c> (<see cref="MediaSeekBar"/>, 0–100), <c>PART_Position</c> and <c>PART_Duration</c>
/// (<see cref="TextBlock"/>), <c>PART_Volume</c> (<see cref="MediaSeekBar"/>, optional),
/// <c>PART_BigPlay</c> (<see cref="MediaBigPlayButton"/>, optional) and <c>PART_Status</c> (<see cref="TextBlock"/>,
/// optional). A custom template may omit any part; the video and the control methods still work.
/// </para>
/// <para>
/// The transport bar fades in on pointer activity and fades out after a short idle period while playing; it stays
/// visible while paused so the volume and skip controls remain reachable. Dragging the seek slider pauses playback
/// and previews the target frame, and releasing leaves playback paused at that position. The bar's surface, track
/// and accent come from the active theme; its text is white like the system player.
/// </para>
/// <para>
/// Video is decoded by Media Foundation's Source Reader to RGB32 and painted by this control; AAC is decoded to PCM
/// and played through WinMM <c>waveOut</c>. <see cref="Volume"/> scales those PCM samples, so it changes only this
/// player and takes effect on the next buffer; it never writes the device or app-session volume. The control never
/// uses WPF or EVR and needs no extra package. Media Foundation is Windows-only; audio falls back to silence when no
/// output device is available.
/// </para>
/// </remarks>
public sealed class VideoView : TemplatedControl
{
    private const int MfVersion = 0x00020070;
    private const int VtI8 = 20;
    private const int VtUi8 = 21;
    private const int AllStreams = unchecked((int)0xFFFFFFFE);
    private const int FirstVideoStream = unchecked((int)0xFFFFFFFC);
    private const int FirstAudioStream = unchecked((int)0xFFFFFFFD);
    private const int MediaSourceStream = unchecked((int)0xFFFFFFFF);
    private const int EndOfStream = 0x2;
    private const int WaveFormatPcm = 1;
    private const int TimeMs = 1;
    private const int TimeSamples = 2;
    private const int TimeBytes = 4;
    private const uint WaveMapper = unchecked((uint)-1);
    private const uint WaveHeaderDone = 0x1;
    private const uint WaveHeaderPrepared = 0x2;
    // 队列长度决定音量/暂停要等多久才听到；4×20ms 约留 80ms 延迟与 80ms 余量。
    private const int AudioBufferCount = 4;
    private const int AudioSlicesPerSecond = 50;
    private static readonly TimeSpan SkipStep = TimeSpan.FromSeconds(10d);

    private static Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static Guid SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static Guid VideoMajor = new("73646976-0000-0010-8000-00AA00389B71");
    private static Guid Rgb32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static Guid PresentationDuration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static Guid EnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static Guid AudioMajor = new("73647561-0000-0010-8000-00AA00389B71");
    private static Guid PcmSubtype = new("00000001-0000-0010-8000-00AA00389B71");
    private static Guid AudioChannels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static Guid AudioSampleRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static Guid AudioBits = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static Guid AudioBlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static Guid AudioAvgBytes = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");

    private readonly object _frameGate = new();
    private readonly object _audioGate = new();
    private readonly Timer _present = new() { Interval = 33 };
    private readonly ManualResetEventSlim _seekSignal = new(false);
    private readonly ManualResetEventSlim _audioSeekSignal = new(false);

    private Bitmap? _frame;
    private bool _runtimeAcquired;
    private VisualElement? _chromePart;
    private Button? _bigPlayPart;
    private Button? _playPausePart;
    private Button? _rewindPart;
    private Button? _forwardPart;
    private MediaSeekBar? _seekPart;
    private MediaSeekBar? _volumePart;
    private TextBlock? _positionPart;
    private TextBlock? _durationPart;
    private TextBlock? _statusPart;
    private bool _updatingSeek;
    private bool _updatingVolume;
    private bool _seekDragging;
    private bool _volumeDragging;
    private TimeSpan? _pendingSeek;
    private DateTime _lastPointerActivity = DateTime.UtcNow;
    private int _uiTick;
    private Thread? _decodeThread;
    private Thread? _audioThread;
    private string? _sourcePath;
    private readonly ManualResetEventSlim _audioReady = new(false);
    private readonly List<AudioBuffer> _audioBuffers = [];
    private byte[] _audioPending = new byte[0];
    private int _audioPendingStart;
    private int _audioPendingCount;
    private int _audioFadeFrames;
    // 音量按 PCM 采样做软件增益，不走 waveOutSetVolume：后者改的是本进程的 app-session 音量。
    private int _audioGainQ16 = (int)(0.75d * 65536d);
    // 上一块实际写出的增益；增益变化时从它线性过渡到新值，避免缓冲边界爆音（暂停改音量再播放时必现）。
    private int _audioGainAppliedQ16 = (int)(0.75d * 65536d);
    private IntPtr _waveOut;
    private volatile bool _audioActive;
    private int _audioSampleRate = 48000;
    private int _audioBlockAlign = 4;
    private long _audioBaseTicks;
    private long _audioClockTicks;
    private long _audioSeekTicks = -1;
    private long _durationTicks;
    private long _positionTicks;
    private long _seekTicks = -1;
    private int _frameReady;
    private volatile bool _stop;
    private volatile bool _paused;
    private volatile bool _playing;
    private volatile bool _ended;
    private bool _disposed;

    /// <summary>Raised when the media is open and the first frame is about to be read.</summary>
    public event EventHandler? MediaOpened;

    /// <summary>Raised when playback reaches the end of the stream.</summary>
    public event EventHandler? PlaybackEnded;

    /// <summary>Raised when the media backend reports an error.</summary>
    public event EventHandler<string>? MediaFailed;

    /// <summary>The media file to open.</summary>
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(string), typeof(VideoView),
        new PropertyMetadata(string.Empty)
        {
            AffectsRender = false,
            VisualPropertyChangedCallback = static (target, args) => ((VideoView)target).OnSourceChanged(args.NewValue as string),
        });

    /// <summary>Whether a new source starts playing immediately.</summary>
    public static readonly DependencyProperty AutoPlayProperty = DependencyProperty.Register(
        nameof(AutoPlay), typeof(bool), typeof(VideoView),
        new PropertyMetadata(true) { AffectsRender = false });

    /// <summary>The audio volume, from 0 to 1.</summary>
    public static readonly DependencyProperty VolumeProperty = DependencyProperty.Register(
        nameof(Volume), typeof(double), typeof(VideoView),
        new PropertyMetadata(0.75d, null, static (_, value) => Clamp(value is double volume ? volume : 0.75d, 0d, 1d))
        {
            AffectsRender = false,
            VisualPropertyChangedCallback = static (target, args) => ((VideoView)target).OnVolumeChanged(args.NewValue is double volume ? volume : 0.75d),
        });

    /// <summary>Creates the video surface and starts presenting decoded frames.</summary>
    public VideoView()
    {
        _present.Tick += OnPresentTick;
        _present.Start();
    }

    /// <summary>The media file to open; assigning opens the file and starts playback.</summary>
    public string Source
    {
        get => (string?)GetValue(SourceProperty) ?? string.Empty;
        set => SetValue(SourceProperty, value ?? string.Empty);
    }

    /// <summary>Whether assigning <see cref="Source"/> starts playback immediately.</summary>
    public bool AutoPlay
    {
        get => (bool)GetValue(AutoPlayProperty)!;
        set => SetValue(AutoPlayProperty, value);
    }

    /// <summary>The duration reported by the media source.</summary>
    public TimeSpan Duration => TimeSpan.FromTicks(Interlocked.Read(ref _durationTicks));

    /// <summary>Whether playback is currently running.</summary>
    public bool IsPlaying => _playing && !_paused;

    /// <summary>The current playback position; assigning seeks the source.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public TimeSpan Position
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _positionTicks));
        set
        {
            var ticks = Math.Max(0, value.Ticks);
            Interlocked.Exchange(ref _positionTicks, ticks);
            Interlocked.Exchange(ref _seekTicks, ticks);
            Interlocked.Exchange(ref _audioSeekTicks, ticks);
            _ended = false;
            _seekSignal.Set();
            _audioSeekSignal.Set();
        }
    }

    /// <summary>The audio volume, from 0 to 1.</summary>
    public double Volume
    {
        get => (double)GetValue(VolumeProperty)!;
        set => SetValue(VolumeProperty, value);
    }

    /// <summary>Opens <paramref name="path"/> and starts decoding.</summary>
    /// <param name="path">A local media file path.</param>
    public void Open(string path)
    {
        if (_disposed)
        {
            return;
        }

        StartDecode(path);
    }

    /// <summary>Starts or resumes playback.</summary>
    public void Play()
    {
        // PlaybackEnded 在解码线程退出前投递：到过流尾时线程可能还活着，也要按重播处理。
        if (!_playing
            && (_ended || _decodeThread is not { IsAlive: true })
            && _sourcePath is { } source)
        {
            // 播完后再按 Play 从开头重放；其余情况从当前/待定位位置继续。
            // 末帧位置接近时长，原样续播会立刻再读到流尾。
            var start = _ended ? 0 : Interlocked.Read(ref _seekTicks);
            if (start < 0)
            {
                start = Interlocked.Read(ref _positionTicks);
            }

            StartDecode(source);
            Interlocked.Exchange(ref _seekTicks, start);
            Interlocked.Exchange(ref _audioSeekTicks, start);
            Interlocked.Exchange(ref _positionTicks, start);
        }

        _paused = false;
        _playing = true;
        _seekSignal.Set();
        _audioSeekSignal.Set();
        if (_waveOut != IntPtr.Zero)
        {
            var handle = _waveOut;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    _ = waveOutRestart(handle);
                }
                catch
                {
                }
            });
        }

        UpdateTemplateParts();
        ShowChrome();
    }

    /// <summary>Seeks to <paramref name="position"/>.</summary>
    /// <param name="position">The target position; negative values clamp to the start.</param>
    public void Seek(TimeSpan position) => Position = position;

    /// <summary>Pauses playback and keeps the current frame.</summary>
    public void Pause()
    {
        _paused = true;
        _playing = false;
        if (_waveOut != IntPtr.Zero)
        {
            var handle = _waveOut;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    _ = waveOutPause(handle);
                }
                catch
                {
                }
            });
        }

        UpdateTemplateParts();
        ShowChrome();
    }

    private void Shutdown()
    {
        _stop = true;
        _seekSignal.Set();
        _audioSeekSignal.Set();
        _audioReady.Set();
        var thread = _decodeThread;
        _decodeThread = null;
        var audioThread = _audioThread;
        _audioThread = null;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            _ = thread.Join(1000);
        }

        if (audioThread is not null && audioThread != Thread.CurrentThread)
        {
            _ = audioThread.Join(1000);
        }

        CloseAudio();
        _audioActive = false;

        _playing = false;
        _paused = false;
        _ended = false;
        lock (_frameGate)
        {
            _frame?.Dispose();
            _frame = null;
        }

        Interlocked.Exchange(ref _durationTicks, 0);
        Interlocked.Exchange(ref _positionTicks, 0);
        Interlocked.Exchange(ref _seekTicks, -1);
        Interlocked.Exchange(ref _audioSeekTicks, -1);
        _sourcePath = null;
        UpdateTemplateParts();

        if (_runtimeAcquired)
        {
            ReleaseRuntime();
            _runtimeAcquired = false;
        }
    }

    private static readonly object RuntimeGate = new();
    private static int _runtimeUsers;
    private static bool _runtimeStarted;

    private static bool AcquireRuntime()
    {
        lock (RuntimeGate)
        {
            if (_runtimeUsers++ == 0)
            {
                _runtimeStarted = MFStartup(MfVersion, 0) >= 0;
            }

            return _runtimeStarted;
        }
    }

    private static void ReleaseRuntime()
    {
        lock (RuntimeGate)
        {
            if (_runtimeUsers > 0 && --_runtimeUsers == 0 && _runtimeStarted)
            {
                _ = MFShutdown();
                _runtimeStarted = false;
            }
        }
    }

    /// <inheritdoc />
    protected override void RenderContent(Graphics graphics)
    {
        // The template root is a child and paints after this method: the video stays behind the transport UI.
        base.RenderContent(graphics);
        DrawVideo(graphics);
    }

    private void DrawVideo(Graphics graphics)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        using (var black = new SolidBrush(Color.Black))
        {
            graphics.FillRectangle(black, 0, 0, width, height);
        }

        lock (_frameGate)
        {
            if (_frame is not { } frame || width <= 0 || height <= 0)
            {
                return;
            }

            var scale = Math.Min(width / frame.Width, height / frame.Height);
            var drawWidth = frame.Width * scale;
            var drawHeight = frame.Height * scale;
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            graphics.DrawImage(
                frame,
                new RectangleF((width - drawWidth) / 2f, (height - drawHeight) / 2f, drawWidth, drawHeight));
        }
    }

    /// <summary>Stops decoding and releases the last decoded frame.</summary>
    public void Stop() => Shutdown();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _present.Stop();
            _present.Dispose();
            Shutdown();
        }

        base.Dispose(disposing);
    }

    private void OnPresentTick(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _frameReady, 0) != 0)
        {
            InvalidateVisual();
        }

        if (_volumeDragging
            && (_volumePart is null
                || !_volumePart.IsDragging
                || (System.Windows.Forms.Control.MouseButtons & System.Windows.Forms.MouseButtons.Left) == 0))
        {
            _volumeDragging = false;
            ShowChrome();
        }

        if (++_uiTick % 4 == 0)
        {
            UpdateTemplateParts();
        }

        UpdateChrome();
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(VisualPointerEventArgs args)
    {
        base.OnPointerPressed(args);
        ShowChrome();
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(VisualPointerEventArgs args)
    {
        base.OnPointerMoved(args);
        ShowChrome();
    }

    /// <inheritdoc />
    protected override void OnPointerEntered(VisualPointerEventArgs args)
    {
        base.OnPointerEntered(args);
        ShowChrome();
    }

    /// <inheritdoc />
    protected override void OnPointerExited(VisualPointerEventArgs args)
    {
        base.OnPointerExited(args);
        _lastPointerActivity = DateTime.UtcNow;
    }

    private void ShowChrome()
    {
        _lastPointerActivity = DateTime.UtcNow;
        if (_chromePart is not null)
        {
            _chromePart.IsHitTestVisible = true;
        }
    }

    private void UpdateChrome()
    {
        if (_chromePart is null)
        {
            return;
        }

        var idle = (DateTime.UtcNow - _lastPointerActivity).TotalMilliseconds;
        var show = _seekDragging || _volumeDragging || !IsPlaying || _chromePart.IsPointerOver || idle < 2500d;
        var target = show ? 1d : 0d;
        var opacity = _chromePart.Opacity;
        if (Math.Abs(opacity - target) > 0.01d)
        {
            const double step = 0.15d;
            opacity = target > opacity ? Math.Min(target, opacity + step) : Math.Max(target, opacity - step);
            _chromePart.Opacity = opacity;
        }

        var hitTest = show || opacity > 0.15d;
        if (_chromePart.IsHitTestVisible != hitTest)
        {
            _chromePart.IsHitTestVisible = hitTest;
        }

        if (_bigPlayPart is not null)
        {
            var visible = !IsPlaying && hitTest;
            var bigOpacity = visible ? _chromePart.Opacity : 0d;
            if (Math.Abs(_bigPlayPart.Opacity - bigOpacity) > 0.001d)
            {
                _bigPlayPart.Opacity = bigOpacity;
            }

            if (_bigPlayPart.IsHitTestVisible != visible)
            {
                _bigPlayPart.IsHitTestVisible = visible;
            }

            if (!string.Equals(_bigPlayPart.Text, "▶", StringComparison.Ordinal))
            {
                _bigPlayPart.Text = "▶";
            }
        }
    }

    private void OnSeekStarted(object? sender, EventArgs e)
    {
        _seekDragging = true;
        if (IsPlaying)
        {
            Pause();
        }

        _pendingSeek = Position;
        ShowChrome();
    }

    private void OnSeekCompleted(object? sender, EventArgs e)
    {
        _seekDragging = false;
        var target = _pendingSeek;
        _pendingSeek = null;
        if (target is { } seek)
        {
            Position = seek;
        }

        UpdateTemplateParts();
        ShowChrome();
    }

    private void PreviewSeek(TimeSpan position)
    {
        Interlocked.Exchange(ref _seekTicks, Math.Max(0, position.Ticks));
        _seekSignal.Set();
    }

    private void OnSourceChanged(string? value)
    {
        if (_disposed)
        {
            return;
        }

        if (value is null || string.IsNullOrWhiteSpace(value))
        {
            Stop();
            return;
        }

        Open(value);
        if (!AutoPlay)
        {
            Pause();
        }
    }

    private void OnVolumeChanged(double value)
    {
        // 增益落在下一块 PCM 上，拖动过程中也即时生效；不碰 app-session 音量，进程内其它播放器不受影响。
        var clamped = Clamp(value, 0d, 1d);
        Interlocked.Exchange(ref _audioGainQ16, (int)Math.Round(clamped * 65536d));

        if (_volumePart is not null && !_volumeDragging)
        {
            _updatingVolume = true;
            try
            {
                _volumePart.Value = clamped * 100d;
            }
            finally
            {
                _updatingVolume = false;
            }
        }
    }

    /// <inheritdoc />
    protected override void OnTemplateChanged()
    {
        base.OnTemplateChanged();
        _chromePart = GetTemplateChild<VisualElement>("PART_Transport");
        _bigPlayPart = GetTemplateChild<Button>("PART_BigPlay");
        _playPausePart = GetTemplateChild<Button>("PART_PlayPause");
        _rewindPart = GetTemplateChild<Button>("PART_Rewind");
        _forwardPart = GetTemplateChild<Button>("PART_Forward");
        _seekPart = GetTemplateChild<MediaSeekBar>("PART_Seek");
        _volumePart = GetTemplateChild<MediaSeekBar>("PART_Volume");
        _positionPart = GetTemplateChild<TextBlock>("PART_Position");
        _durationPart = GetTemplateChild<TextBlock>("PART_Duration");
        _statusPart = GetTemplateChild<TextBlock>("PART_Status");
        if (_playPausePart is not null)
        {
            _playPausePart.Click += OnPlayPauseClicked;
        }

        if (_bigPlayPart is not null)
        {
            _bigPlayPart.Click += OnPlayPauseClicked;
        }

        if (_rewindPart is not null)
        {
            _rewindPart.Click += OnRewindClicked;
        }

        if (_forwardPart is not null)
        {
            _forwardPart.Click += OnForwardClicked;
        }

        if (_seekPart is not null)
        {
            _seekPart.Minimum = 0d;
            _seekPart.Maximum = 100d;
            _seekPart.SeekStarted += OnSeekStarted;
            _seekPart.ValueChanged += OnSeekPartChanged;
            _seekPart.SeekCompleted += OnSeekCompleted;
        }

        if (_volumePart is not null)
        {
            _volumePart.Minimum = 0d;
            _volumePart.Maximum = 100d;
            _volumePart.SeekStarted += OnVolumeStarted;
            _volumePart.ValueChanged += OnVolumePartChanged;
            _volumePart.SeekCompleted += OnVolumeCompleted;
        }

        UpdateTemplateParts();
        _lastPointerActivity = DateTime.UtcNow;
        UpdateChrome();
    }

    /// <inheritdoc />
    protected override void OnTemplateChanging()
    {
        if (_playPausePart is not null)
        {
            _playPausePart.Click -= OnPlayPauseClicked;
        }

        if (_bigPlayPart is not null)
        {
            _bigPlayPart.Click -= OnPlayPauseClicked;
        }

        if (_rewindPart is not null)
        {
            _rewindPart.Click -= OnRewindClicked;
        }

        if (_forwardPart is not null)
        {
            _forwardPart.Click -= OnForwardClicked;
        }

        if (_seekPart is not null)
        {
            _seekPart.SeekStarted -= OnSeekStarted;
            _seekPart.ValueChanged -= OnSeekPartChanged;
            _seekPart.SeekCompleted -= OnSeekCompleted;
        }

        if (_volumePart is not null)
        {
            _volumePart.SeekStarted -= OnVolumeStarted;
            _volumePart.ValueChanged -= OnVolumePartChanged;
            _volumePart.SeekCompleted -= OnVolumeCompleted;
        }

        _chromePart = null;
        _bigPlayPart = null;
        _playPausePart = null;
        _rewindPart = null;
        _forwardPart = null;
        _seekPart = null;
        _volumePart = null;
        _positionPart = null;
        _durationPart = null;
        _statusPart = null;
        _seekDragging = false;
        _volumeDragging = false;
        _pendingSeek = null;
        base.OnTemplateChanging();
    }

    private void UpdateTemplateParts()
    {
        if (_playPausePart is not null)
        {
            _playPausePart.Text = IsPlaying ? "Ⅱ" : "▶";
        }

        var total = Duration;
        var position = Position;
        if (position > total)
        {
            position = total;
        }

        if (_positionPart is not null)
        {
            _positionPart.Text = Format(_seekDragging && _pendingSeek is { } pending ? pending : position);
        }

        if (_durationPart is not null)
        {
            _durationPart.Text = Format(total);
        }

        // 拖动期间拇指归用户；周期更新不能把目标位置改回去。
        if (_seekPart is not null && !_seekDragging)
        {
            _updatingSeek = true;
            try
            {
                _seekPart.Value = total.TotalSeconds <= 0d
                    ? 0d
                    : position.TotalSeconds / total.TotalSeconds * 100d;
            }
            finally
            {
                _updatingSeek = false;
            }
        }

        if (_volumePart is not null && !_volumeDragging)
        {
            _updatingVolume = true;
            try
            {
                _volumePart.Value = Volume * 100d;
            }
            finally
            {
                _updatingVolume = false;
            }
        }
    }

    private void OnPlayPauseClicked(object? sender, EventArgs e)
    {
        if (IsPlaying)
        {
            Pause();
        }
        else
        {
            Play();
        }
    }

    private void OnRewindClicked(object? sender, EventArgs e) => Skip(-SkipStep);

    private void OnForwardClicked(object? sender, EventArgs e) => Skip(SkipStep);

    private void Skip(TimeSpan delta)
    {
        var total = Duration;
        if (total <= TimeSpan.Zero)
        {
            return;
        }

        var target = Position + delta;
        if (target < TimeSpan.Zero)
        {
            target = TimeSpan.Zero;
        }
        else if (target > total)
        {
            target = total;
        }

        Position = target;
        ShowChrome();
    }

    private void OnSeekPartChanged(object? sender, EventArgs e)
    {
        if (_updatingSeek || _seekPart is null)
        {
            return;
        }

        var total = Duration;
        if (total <= TimeSpan.Zero)
        {
            return;
        }

        var target = TimeSpan.FromSeconds(total.TotalSeconds * (_seekPart.Value / 100d));
        if (_seekDragging)
        {
            _pendingSeek = target;
            PreviewSeek(target);
            if (_positionPart is not null)
            {
                _positionPart.Text = Format(target);
            }

            ShowChrome();
            return;
        }

        Position = target;
    }

    private void OnVolumeStarted(object? sender, EventArgs e)
    {
        _volumeDragging = true;
        ShowChrome();
    }

    private void OnVolumeCompleted(object? sender, EventArgs e)
    {
        _volumeDragging = false;
        ShowChrome();
    }

    private void OnVolumePartChanged(object? sender, EventArgs e)
    {
        if (_updatingVolume || _volumePart is null)
        {
            return;
        }

        Volume = _volumePart.Value / 100d;
    }

    private static string Format(TimeSpan value)
        => $"{(int)value.TotalMinutes}:{value.Seconds:00}";

    private static double Clamp(double value, double min, double max)
        => double.IsNaN(value) ? min : value < min ? min : value > max ? max : value;

    private void StartDecode(string path)
    {
        Shutdown();
        _sourcePath = path;
        if (!AcquireRuntime())
        {
            ReleaseRuntime();
            RaiseFailed("Media Foundation unavailable");
            return;
        }

        _runtimeAcquired = true;
        _stop = false;
        _paused = false;
        _audioReady.Reset();
        _seekSignal.Reset();
        _audioSeekSignal.Reset();
        var audioThread = new Thread(() => AudioLoop(path))
        {
            IsBackground = true,
            Name = "Easel MF audio",
        };
        audioThread.SetApartmentState(ApartmentState.MTA);
        _audioThread = audioThread;
        audioThread.Start();
        var thread = new Thread(() => DecodeLoop(path))
        {
            IsBackground = true,
            Name = "Easel MF video",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        _decodeThread = thread;
        thread.Start();
    }

    private void DecodeLoop(string path)
    {
        IMFSourceReader? reader = null;
        IMFMediaType? outputType = null;
        try
        {
            _ = CoInitializeEx(IntPtr.Zero, 0);

            var url = new Uri(path).AbsoluteUri;
            IMFAttributes? attributes = null;
            if (MFCreateAttributes(out attributes, 1) >= 0 && attributes is not null)
            {
                var key = EnableVideoProcessing;
                _ = attributes.SetUINT32(ref key, 1);
            }

            var hr = MFCreateSourceReaderFromURL(url, attributes, out reader);
            if (attributes is not null)
            {
                _ = Marshal.ReleaseComObject(attributes);
            }

            if (hr < 0 || reader is null)
            {
                RaiseFailed($"MFCreateSourceReaderFromURL 0x{hr:X8}");
                return;
            }

            _ = reader.SetStreamSelection(AllStreams, false);
            _ = reader.SetStreamSelection(FirstVideoStream, true);

            var width = 0;
            var height = 0;
            var stride = 0;
            if (reader.GetNativeMediaType(FirstVideoStream, 0, out var native) >= 0 && native is not null)
            {
                if (native.GetUINT64(ref FrameSize, out var packed) >= 0)
                {
                    width = (int)(packed >> 32);
                    height = (int)(packed & 0xFFFFFFFF);
                }

                if (native.GetUINT32(ref DefaultStride, out var declared) >= 0)
                {
                    stride = unchecked((int)declared);
                }

                _ = Marshal.ReleaseComObject(native);
            }

            hr = MFCreateMediaType(out outputType);
            if (hr < 0 || outputType is null)
            {
                RaiseFailed($"MFCreateMediaType 0x{hr:X8}");
                return;
            }

            _ = outputType.SetGUID(ref MajorType, ref VideoMajor);
            _ = outputType.SetGUID(ref SubType, ref Rgb32);
            hr = reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, outputType);
            if (hr < 0)
            {
                RaiseFailed($"SetCurrentMediaType 0x{hr:X8}");
                return;
            }

            if (reader.GetCurrentMediaType(FirstVideoStream, out var current) >= 0 && current is not null)
            {
                if (current.GetUINT64(ref FrameSize, out var packed) >= 0)
                {
                    width = (int)(packed >> 32);
                    height = (int)(packed & 0xFFFFFFFF);
                }

                if (current.GetUINT32(ref DefaultStride, out var declared) >= 0)
                {
                    stride = unchecked((int)declared);
                }

                _ = Marshal.ReleaseComObject(current);
            }

            if (width <= 0 || height <= 0)
            {
                RaiseFailed("Media has no video stream");
                return;
            }

            if (stride == 0)
            {
                stride = width * 4;
            }

            var duration = new PropVariant();
            var durationHr = reader.GetPresentationAttribute(MediaSourceStream, ref PresentationDuration, out duration);
            if (durationHr >= 0 && TryTicks(duration, out var ticks))
            {
                Interlocked.Exchange(ref _durationTicks, ticks);
            }

            _ = _audioReady.Wait(500);
            Raise(() =>
            {
                if (_statusPart is not null)
                {
                    _statusPart.Text = string.Empty;
                }

                MediaOpened?.Invoke(this, EventArgs.Empty);
            });
            _playing = true;

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var firstTimestamp = -1L;
            var seekFloor = -1L;
            while (!_stop)
            {
                var seek = Interlocked.Exchange(ref _seekTicks, -1);
                if (seek >= 0)
                {
                    var type = Guid.Empty;
                    var position = new PropVariant { VariantType = VtI8, Int64 = seek };
                    _ = reader.SetCurrentPosition(ref type, ref position);
                    _ = reader.Flush(FirstVideoStream);
                    firstTimestamp = -1;
                    clock.Restart();
                    Interlocked.Exchange(ref _positionTicks, seek);
                    seekFloor = seek;
                    if (_paused)
                    {
                        // 关键帧可能在目标之前很远；暂停预览要解码到目标帧，不能停在关键帧。
                        if (ShowFrameAt(reader, seek, width, height, stride, out var frameTimestamp))
                        {
                            Interlocked.Exchange(ref _positionTicks, frameTimestamp);
                        }

                        seekFloor = -1;
                    }
                }

                if (_paused)
                {
                    _seekSignal.Wait(250);
                    _seekSignal.Reset();
                    firstTimestamp = -1;
                    clock.Restart();
                    continue;
                }

                hr = reader.ReadSample(FirstVideoStream, 0, out _, out var flags, out var timestamp, out var sample);
                if (hr < 0)
                {
                    RaiseFailed($"ReadSample 0x{hr:X8}");
                    return;
                }

                if ((flags & EndOfStream) != 0)
                {
                    _ended = true;
                    _playing = false;
                    Raise(() => PlaybackEnded?.Invoke(this, EventArgs.Empty));
                    return;
                }

                if (sample is null)
                {
                    continue;
                }

                // 播放中的 seek 也从关键帧开始；先丢弃目标之前的帧，画面不会跳回关键帧。
                if (seekFloor >= 0 && timestamp < seekFloor)
                {
                    _ = Marshal.ReleaseComObject(sample);
                    continue;
                }

                if (seekFloor >= 0)
                {
                    seekFloor = -1;
                }

                try
                {
                    if (CopySample(sample, width, height, stride))
                    {
                        Interlocked.Exchange(ref _positionTicks, timestamp);
                    }
                }
                finally
                {
                    _ = Marshal.ReleaseComObject(sample);
                }

                if (firstTimestamp < 0)
                {
                    firstTimestamp = timestamp;
                    clock.Restart();
                }

                if (_audioActive)
                {
                    while (!_stop && !_paused && _audioActive && Interlocked.Read(ref _audioClockTicks) < timestamp)
                    {
                        Thread.Sleep(2);
                    }
                }
                else
                {
                    var target = timestamp - firstTimestamp;
                    while (!_stop && !_paused && clock.ElapsedTicks < target)
                    {
                        var remaining = (target - clock.ElapsedTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
                        Thread.Sleep(remaining > 0.002 ? 2 : 0);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            RaiseFailed(exception.Message);
        }
        finally
        {
            if (outputType is not null)
            {
                _ = Marshal.ReleaseComObject(outputType);
            }

            if (reader is not null)
            {
                _ = Marshal.ReleaseComObject(reader);
            }
        }
    }

    // 暂停预览：Source Reader 从目标之前的关键帧开始，必须解码到目标帧再显示。
    private bool ShowFrameAt(IMFSourceReader reader, long target, int width, int height, int stride, out long frameTimestamp)
    {
        frameTimestamp = target;
        IMFSample? candidate = null;
        var candidateTimestamp = -1L;
        for (var read = 0; read < 900 && !_stop; read++)
        {
            var hr = reader.ReadSample(FirstVideoStream, 0, out _, out var flags, out var timestamp, out var sample);
            if (hr < 0 || (flags & EndOfStream) != 0 || sample is null)
            {
                break;
            }

            if (candidate is not null)
            {
                _ = Marshal.ReleaseComObject(candidate);
            }

            candidate = sample;
            candidateTimestamp = timestamp;
            if (timestamp >= target)
            {
                break;
            }
        }

        if (candidate is null)
        {
            return false;
        }

        try
        {
            if (!CopySample(candidate, width, height, stride))
            {
                return false;
            }

            frameTimestamp = candidateTimestamp;
            return true;
        }
        finally
        {
            _ = Marshal.ReleaseComObject(candidate);
        }
    }

    private bool CopySample(IMFSample sample, int width, int height, int stride)
    {
        var convertHr = sample.ConvertToContiguousBuffer(out var buffer);
        if (convertHr < 0 || buffer is null)
        {
            var countHr = sample.GetBufferCount(out var bufferCount);
            if (countHr >= 0 && bufferCount > 0)
            {
                _ = sample.GetBufferByIndex(0, out buffer);
            }
        }

        if (buffer is null)
        {
            return false;
        }

        try
        {
            if (buffer.Lock(out var data, out _, out var length) < 0)
            {
                return false;
            }

            try
            {
                CopyFrame(data, length, width, height, stride);
                return true;
            }
            finally
            {
                _ = buffer.Unlock();
            }
        }
        finally
        {
            _ = Marshal.ReleaseComObject(buffer);
        }
    }

    // Zero-dependency audio: MF Source Reader decodes AAC to PCM, WinMM waveOut plays it.
    private void AudioLoop(string path)
    {
        IMFSourceReader? reader = null;
        IMFMediaType? outputType = null;
        try
        {
            _ = CoInitializeEx(IntPtr.Zero, 0);

            var url = new Uri(path).AbsoluteUri;
            var readerHr = MFCreateSourceReaderFromURL(url, null, out reader);
            if (readerHr < 0 || reader is null)
            {
                return;
            }

            _ = reader.SetStreamSelection(AllStreams, false);
            _ = reader.SetStreamSelection(FirstAudioStream, true);

            var channels = 2;
            var rate = 48000;
            if (reader.GetNativeMediaType(FirstAudioStream, 0, out var native) >= 0 && native is not null)
            {
                if (native.GetUINT32(ref AudioChannels, out var declaredChannels) >= 0 && declaredChannels > 0)
                {
                    channels = (int)declaredChannels;
                }

                if (native.GetUINT32(ref AudioSampleRate, out var declaredRate) >= 0 && declaredRate > 0)
                {
                    rate = (int)declaredRate;
                }

                _ = Marshal.ReleaseComObject(native);
            }

            var configured = false;
            var blockAlign = channels * 2;
            foreach (var candidateRate in new[] { rate, 48000, 44100 }.Distinct())
            {
                if (MFCreateMediaType(out outputType) < 0 || outputType is null)
                {
                    break;
                }

                _ = outputType.SetGUID(ref MajorType, ref AudioMajor);
                _ = outputType.SetGUID(ref SubType, ref PcmSubtype);
                _ = outputType.SetUINT32(ref AudioChannels, (uint)channels);
                _ = outputType.SetUINT32(ref AudioSampleRate, (uint)candidateRate);
                _ = outputType.SetUINT32(ref AudioBits, 16);
                _ = outputType.SetUINT32(ref AudioBlockAlign, (uint)blockAlign);
                _ = outputType.SetUINT32(ref AudioAvgBytes, (uint)(candidateRate * channels * 2));
                if (reader.SetCurrentMediaType(FirstAudioStream, IntPtr.Zero, outputType) >= 0)
                {
                    rate = candidateRate;
                    configured = true;
                    break;
                }

                _ = Marshal.ReleaseComObject(outputType);
                outputType = null;
            }

            if (!configured)
            {
                return;
            }

            // 以解码器实际接受的格式为准；格式猜错会让 PCM 帧被切断并发出爆音。
            if (reader.GetCurrentMediaType(FirstAudioStream, out var current) >= 0 && current is not null)
            {
                if (current.GetUINT32(ref AudioChannels, out var actualChannels) >= 0 && actualChannels > 0)
                {
                    channels = (int)actualChannels;
                }

                if (current.GetUINT32(ref AudioSampleRate, out var actualRate) >= 0 && actualRate > 0)
                {
                    rate = (int)actualRate;
                }

                if (current.GetUINT32(ref AudioBlockAlign, out var actualAlign) >= 0 && actualAlign > 0)
                {
                    blockAlign = (int)actualAlign;
                }

                _ = Marshal.ReleaseComObject(current);
            }

            _audioSampleRate = rate;
            _audioBlockAlign = Math.Max(1, blockAlign);
            var opened = OpenWaveOut(rate, channels);
            if (!opened)
            {
                return;
            }

            _audioActive = true;
            _audioReady.Set();

            var ended = false;
            while (!_stop)
            {
                var seek = Interlocked.Exchange(ref _audioSeekTicks, -1);
                if (seek >= 0)
                {
                    SeekAudio(reader, seek);
                }

                if (_paused)
                {
                    _audioSeekSignal.Wait(250);
                    _audioSeekSignal.Reset();
                    continue;
                }

                var buffer = GetFreeAudioBuffer();
                if (buffer is null)
                {
                    UpdateAudioClock();
                    Thread.Sleep(2);
                    continue;
                }

                var filled = FillAudioBuffer(reader, buffer, out ended);
                if (filled > 0)
                {
                    QueueAudioBuffer(buffer, filled);
                }

                UpdateAudioClock();
                if (ended)
                {
                    while (!_stop && HasQueuedAudio())
                    {
                        UpdateAudioClock();
                        Thread.Sleep(10);
                    }

                    break;
                }
            }
        }
        catch (Exception)
        {
            // 音频失败只让视频静音，不影响画面。
        }
        finally
        {
            _audioReady.Set();
            _audioActive = false;
            if (outputType is not null)
            {
                _ = Marshal.ReleaseComObject(outputType);
            }

            if (reader is not null)
            {
                _ = Marshal.ReleaseComObject(reader);
            }

            CloseAudio();
        }
    }

    private bool OpenWaveOut(int rate, int channels)
    {
        CloseAudio();
        var format = new WaveFormatEx
        {
            FormatTag = WaveFormatPcm,
            Channels = (ushort)channels,
            SamplesPerSecond = (uint)rate,
            AvgBytesPerSecond = (uint)(rate * Math.Max(1, _audioBlockAlign)),
            BlockAlign = (ushort)Math.Max(1, _audioBlockAlign),
            BitsPerSample = 16,
            ExtraSize = 0,
        };

        if (waveOutOpen(out var handle, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0) != 0)
        {
            return false;
        }

        _waveOut = handle;
        _audioFadeFrames = Math.Max(1, rate / 200);
        // 设备从静音开始，第一块直接按目标增益，不需要从上一场的增益过渡。
        _audioGainAppliedQ16 = Volatile.Read(ref _audioGainQ16);
        var bufferSize = Math.Max(format.BlockAlign * 64, (int)(format.AvgBytesPerSecond / AudioSlicesPerSecond));
        for (var index = 0; index < AudioBufferCount; index++)
        {
            _audioBuffers.Add(new AudioBuffer
            {
                Data = Marshal.AllocHGlobal(bufferSize),
                HeaderPointer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WaveHeader))),
                Size = bufferSize,
            });
        }

        return true;
    }

    private void CloseAudio()
    {
        lock (_audioGate)
        {
            if (_waveOut != IntPtr.Zero)
            {
                _ = waveOutReset(_waveOut);
                foreach (var buffer in _audioBuffers)
                {
                    if (buffer.Prepared)
                    {
                        _ = waveOutUnprepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf(typeof(WaveHeader)));
                    }
                }

                _ = waveOutClose(_waveOut);
                _waveOut = IntPtr.Zero;
            }

            foreach (var buffer in _audioBuffers)
            {
                if (buffer.Data != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer.Data);
                    buffer.Data = IntPtr.Zero;
                }

                if (buffer.HeaderPointer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer.HeaderPointer);
                    buffer.HeaderPointer = IntPtr.Zero;
                }
            }

            _audioBuffers.Clear();
            _audioPending = new byte[0];
            _audioPendingStart = 0;
            _audioPendingCount = 0;
            _audioFadeFrames = 0;
        }
    }

    private void SeekAudio(IMFSourceReader reader, long ticks)
    {
        if (_waveOut != IntPtr.Zero)
        {
            _ = waveOutReset(_waveOut);
        }

        foreach (var buffer in _audioBuffers)
        {
            if (buffer.Prepared)
            {
                _ = waveOutUnprepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf(typeof(WaveHeader)));
                buffer.Prepared = false;
            }

            buffer.Queued = false;
        }

        _audioPending = new byte[0];
        _audioPendingStart = 0;
        _audioPendingCount = 0;
        _audioFadeFrames = Math.Max(1, _audioSampleRate / 200);

        var type = Guid.Empty;
        var position = new PropVariant { VariantType = VtI8, Int64 = ticks };
        _ = reader.SetCurrentPosition(ref type, ref position);
        _ = reader.Flush(FirstAudioStream);
        _audioBaseTicks = ticks;
        Interlocked.Exchange(ref _audioClockTicks, ticks);
    }

    private AudioBuffer? GetFreeAudioBuffer()
    {
        foreach (var buffer in _audioBuffers)
        {
            if (!buffer.Queued)
            {
                return buffer;
            }

            if (buffer.HeaderPointer == IntPtr.Zero
                || Marshal.PtrToStructure(buffer.HeaderPointer, typeof(WaveHeader)) is not WaveHeader header)
            {
                continue;
            }

            if ((header.Flags & WaveHeaderDone) != 0)
            {
                if (buffer.Prepared)
                {
                    _ = waveOutUnprepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf(typeof(WaveHeader)));
                    buffer.Prepared = false;
                }

                buffer.Queued = false;
                return buffer;
            }
        }

        return null;
    }

    private int FillAudioBuffer(IMFSourceReader reader, AudioBuffer buffer, out bool ended)
    {
        ended = false;
        var written = ConsumePending(buffer.Data, buffer.Size);
        var blockAlign = Math.Max(1, _audioBlockAlign);
        while (written + blockAlign <= buffer.Size)
        {
            var hr = reader.ReadSample(FirstAudioStream, 0, out _, out var flags, out _, out var sample);
            if (hr < 0)
            {
                ended = true;
                break;
            }

            if ((flags & EndOfStream) != 0)
            {
                ended = true;
                break;
            }

            if (sample is null)
            {
                continue;
            }

            try
            {
                var convertHr = sample.ConvertToContiguousBuffer(out var mediaBuffer);
                if (convertHr < 0 || mediaBuffer is null)
                {
                    _ = sample.GetBufferCount(out var count);
                    if (count > 0)
                    {
                        _ = sample.GetBufferByIndex(0, out mediaBuffer);
                    }
                }

                if (mediaBuffer is null)
                {
                    continue;
                }

                if (mediaBuffer.Lock(out var data, out _, out var length) < 0)
                {
                    _ = Marshal.ReleaseComObject(mediaBuffer);
                    continue;
                }

                try
                {
                    // 只搬整帧；跨缓冲的余量留到下一块，切断 PCM 帧会发出爆音。
                    var room = buffer.Size - written;
                    var copy = Math.Min(length, room);
                    copy -= copy % blockAlign;
                    if (copy > 0)
                    {
                        var temp = new byte[copy];
                        Marshal.Copy(data, temp, 0, copy);
                        Marshal.Copy(temp, 0, IntPtr.Add(buffer.Data, written), copy);
                        written += copy;
                    }

                    if (length > copy)
                    {
                        AppendPending(data, copy, length - copy);
                    }

                    if (copy == 0)
                    {
                        break;
                    }
                }
                finally
                {
                    _ = mediaBuffer.Unlock();
                    _ = Marshal.ReleaseComObject(mediaBuffer);
                }
            }
            finally
            {
                _ = Marshal.ReleaseComObject(sample);
            }
        }

        if (ended && written < buffer.Size)
        {
            written += ConsumePending(IntPtr.Add(buffer.Data, written), buffer.Size - written);
        }

        if (ended && written < buffer.Size)
        {
            // 末尾补静音，让最后一帧也能完整播出。
            for (var offset = written; offset < buffer.Size; offset += 4096)
            {
                var count = Math.Min(4096, buffer.Size - offset);
                var silence = new byte[count];
                Marshal.Copy(silence, 0, IntPtr.Add(buffer.Data, offset), count);
            }
        }

        ApplyGain(buffer.Data, written);
        ApplyFade(buffer.Data, written);
        return written;
    }

    // 软件音量：把每个 16 位采样乘以增益。增益是 Q16，65536 为原样。
    // 目标增益变化时，本块前 10ms 从上一块的增益线性过渡，否则跳变会在缓冲边界形成“咔”声。
    private void ApplyGain(IntPtr data, int length)
    {
        var target = Volatile.Read(ref _audioGainQ16);
        var previous = _audioGainAppliedQ16;
        if (target == previous && target >= 65536)
        {
            return;
        }

        var blockAlign = Math.Max(1, _audioBlockAlign);
        var frames = length / blockAlign;
        if (frames <= 0)
        {
            _audioGainAppliedQ16 = target;
            return;
        }

        var rampFrames = target == previous ? 0 : Math.Min(frames, Math.Max(1, _audioSampleRate / 100));
        for (var frame = 0; frame < frames; frame++)
        {
            var gain = frame < rampFrames
                ? previous + (int)((long)(target - previous) * frame / rampFrames)
                : target;
            var offset = frame * blockAlign;
            for (var byteIndex = 0; byteIndex + 1 < blockAlign; byteIndex += 2)
            {
                var sample = Marshal.ReadInt16(data, offset + byteIndex);
                Marshal.WriteInt16(data, offset + byteIndex, (short)((sample * gain) >> 16));
            }
        }

        _audioGainAppliedQ16 = target;
    }

    private int ConsumePending(IntPtr destination, int capacity)
    {
        if (_audioPendingCount <= 0 || capacity <= 0)
        {
            return 0;
        }

        var take = Math.Min(_audioPendingCount, capacity);
        take -= take % Math.Max(1, _audioBlockAlign);
        if (take <= 0)
        {
            return 0;
        }

        Marshal.Copy(_audioPending, _audioPendingStart, destination, take);
        _audioPendingStart += take;
        _audioPendingCount -= take;
        if (_audioPendingCount <= 0)
        {
            _audioPendingStart = 0;
            _audioPending = new byte[0];
        }

        return take;
    }

    private void AppendPending(IntPtr source, int offset, int count)
    {
        if (count <= 0)
        {
            return;
        }

        var combined = new byte[_audioPendingCount + count];
        if (_audioPendingCount > 0)
        {
            Buffer.BlockCopy(_audioPending, _audioPendingStart, combined, 0, _audioPendingCount);
        }

        Marshal.Copy(IntPtr.Add(source, offset), combined, _audioPendingCount, count);
        _audioPending = combined;
        _audioPendingStart = 0;
        _audioPendingCount = combined.Length;
    }

    private void ApplyFade(IntPtr data, int length)
    {
        if (_audioFadeFrames <= 0 || length < Math.Max(1, _audioBlockAlign))
        {
            return;
        }

        var blockAlign = Math.Max(1, _audioBlockAlign);
        var frames = Math.Min(_audioFadeFrames, length / blockAlign);
        for (var frame = 0; frame < frames; frame++)
        {
            var gain = (float)frame / frames;
            var offset = frame * blockAlign;
            for (var channel = 0; channel + 1 < blockAlign; channel += 2)
            {
                var sample = Marshal.ReadInt16(data, offset + channel);
                Marshal.WriteInt16(data, offset + channel, (short)(sample * gain));
            }
        }

        _audioFadeFrames -= frames;
    }

    private void QueueAudioBuffer(AudioBuffer buffer, int length)
    {
        var header = new WaveHeader
        {
            Data = buffer.Data,
            BufferLength = (uint)length,
            Flags = 0,
        };
        Marshal.StructureToPtr(header, buffer.HeaderPointer, false);
        if (waveOutPrepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf(typeof(WaveHeader))) != 0)
        {
            return;
        }

        buffer.Prepared = true;
        if (waveOutWrite(_waveOut, buffer.HeaderPointer, Marshal.SizeOf(typeof(WaveHeader))) == 0)
        {
            buffer.Queued = true;
            return;
        }

        // 写入失败时立刻还原本地状态，下一轮还能复用这块缓冲。
        _ = waveOutUnprepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf(typeof(WaveHeader)));
        buffer.Prepared = false;
    }

    private bool HasQueuedAudio()
    {
        foreach (var buffer in _audioBuffers)
        {
            if (!buffer.Queued)
            {
                continue;
            }

            if (buffer.HeaderPointer == IntPtr.Zero
                || Marshal.PtrToStructure(buffer.HeaderPointer, typeof(WaveHeader)) is not WaveHeader header)
            {
                buffer.Queued = false;
                continue;
            }

            if ((header.Flags & WaveHeaderDone) == 0)
            {
                return true;
            }

            buffer.Queued = false;
        }

        return false;
    }

    private void UpdateAudioClock()
    {
        if (_waveOut == IntPtr.Zero || _audioSampleRate <= 0)
        {
            return;
        }

        var time = new MmTime { Type = TimeBytes };
        var hr = waveOutGetPosition(_waveOut, ref time, Marshal.SizeOf(typeof(MmTime)));
        if (hr != 0)
        {
            time = new MmTime { Type = TimeMs };
            hr = waveOutGetPosition(_waveOut, ref time, Marshal.SizeOf(typeof(MmTime)));
        }


        if (hr == 0)
        {
            var ticks = time.Type == TimeMs
                ? _audioBaseTicks + (long)time.Value * 10_000L
                : _audioBaseTicks + (long)time.Value / Math.Max(1, _audioBlockAlign) * 10_000_000L / _audioSampleRate;
            Interlocked.Exchange(ref _audioClockTicks, ticks);
        }
        else
        {
            // 设备不支持位置查询：退回视频自己的时钟，音频继续播放。
            _audioActive = false;
        }
    }

    private void CopyFrame(IntPtr data, int length, int width, int height, int stride)
    {
        var absoluteStride = Math.Abs(stride);
        var rowBytes = width * 4;
        lock (_frameGate)
        {
            if (_frame is null || _frame.Width != width || _frame.Height != height)
            {
                _frame?.Dispose();
                _frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            }

            var bits = _frame.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                PixelFormat.Format32bppRgb);
            var row = new byte[rowBytes];
            try
            {
                for (var y = 0; y < height; y++)
                {
                    var sourceRow = stride >= 0 ? y : height - 1 - y;
                    var sourceOffset = sourceRow * absoluteStride;
                    if (sourceOffset + rowBytes > length)
                    {
                        break;
                    }

                    Marshal.Copy(IntPtr.Add(data, sourceOffset), row, 0, rowBytes);
                    Marshal.Copy(row, 0, IntPtr.Add(bits.Scan0, y * bits.Stride), rowBytes);
                }
            }
            finally
            {
                _frame.UnlockBits(bits);
            }
        }

        Interlocked.Exchange(ref _frameReady, 1);
    }

    private static bool TryTicks(PropVariant value, out long ticks)
    {
        if (value.VariantType is VtI8 or VtUi8)
        {
            ticks = value.Int64;
            return ticks > 0;
        }

        ticks = 0;
        return false;
    }

    private void Raise(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (Surface is { } surface)
        {
            try
            {
                surface.Post(action);
                return;
            }
            catch (InvalidOperationException)
            {
            }
        }

        action();
    }

    private void RaiseFailed(string message)
    {
        Raise(() =>
        {
            if (_statusPart is not null)
            {
                _statusPart.Text = message;
            }

            MediaFailed?.Invoke(this, message);
        });
    }


    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(int version, int flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType? mediaType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes? attributes, uint initialSize);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int MFCreateSourceReaderFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string url,
        [MarshalAs(UnmanagedType.Interface)] IMFAttributes? attributes,
        out IMFSourceReader? reader);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, int apartment);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VariantType;
        [FieldOffset(8)] public long Int64;
    }

    [ComImport]
    [Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem();
        [PreserveSig] int GetItemType();
        [PreserveSig] int CompareItem();
        [PreserveSig] int Compare();
        [PreserveSig] int GetUINT32(ref Guid key, out uint value);
        [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
        [PreserveSig] int GetDouble();
        [PreserveSig] int GetGUID();
        [PreserveSig] int GetStringLength();
        [PreserveSig] int GetString();
        [PreserveSig] int GetAllocatedString();
        [PreserveSig] int GetBlobSize();
        [PreserveSig] int GetBlob();
        [PreserveSig] int GetAllocatedBlob();
        [PreserveSig] int GetUnknown();
        [PreserveSig] int SetItem();
        [PreserveSig] int DeleteItem();
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid key, uint value);
        [PreserveSig] int SetUINT64();
        [PreserveSig] int SetDouble();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        [PreserveSig] int SetString();
        [PreserveSig] int SetBlob();
        [PreserveSig] int SetUnknown();
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount();
        [PreserveSig] int GetItemByIndex();
        [PreserveSig] int CopyAllItems();
    }

    [ComImport]
    [Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType
    {
        [PreserveSig] int GetItem();
        [PreserveSig] int GetItemType();
        [PreserveSig] int CompareItem();
        [PreserveSig] int Compare();
        [PreserveSig] int GetUINT32(ref Guid key, out uint value);
        [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
        [PreserveSig] int GetDouble();
        [PreserveSig] int GetGUID();
        [PreserveSig] int GetStringLength();
        [PreserveSig] int GetString();
        [PreserveSig] int GetAllocatedString();
        [PreserveSig] int GetBlobSize();
        [PreserveSig] int GetBlob();
        [PreserveSig] int GetAllocatedBlob();
        [PreserveSig] int GetUnknown();
        [PreserveSig] int SetItem();
        [PreserveSig] int DeleteItem();
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid key, uint value);
        [PreserveSig] int SetUINT64();
        [PreserveSig] int SetDouble();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        [PreserveSig] int SetString();
        [PreserveSig] int SetBlob();
        [PreserveSig] int SetUnknown();
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount();
        [PreserveSig] int GetItemByIndex();
        [PreserveSig] int CopyAllItems();
    }

    [ComImport]
    [Guid("045FA593-8799-42B8-BC8D-8968C6453507")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr buffer, out int maxLength, out int currentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int length);
        [PreserveSig] int SetCurrentLength(int length);
        [PreserveSig] int GetMaxLength(out int length);
    }

    [ComImport]
    [Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        [PreserveSig] int GetItem();
        [PreserveSig] int GetItemType();
        [PreserveSig] int CompareItem();
        [PreserveSig] int Compare();
        [PreserveSig] int GetUINT32(ref Guid key, out uint value);
        [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
        [PreserveSig] int GetDouble();
        [PreserveSig] int GetGUID();
        [PreserveSig] int GetStringLength();
        [PreserveSig] int GetString();
        [PreserveSig] int GetAllocatedString();
        [PreserveSig] int GetBlobSize();
        [PreserveSig] int GetBlob();
        [PreserveSig] int GetAllocatedBlob();
        [PreserveSig] int GetUnknown();
        [PreserveSig] int SetItem();
        [PreserveSig] int DeleteItem();
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid key, uint value);
        [PreserveSig] int SetUINT64();
        [PreserveSig] int SetDouble();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        [PreserveSig] int SetString();
        [PreserveSig] int SetBlob();
        [PreserveSig] int SetUnknown();
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount();
        [PreserveSig] int GetItemByIndex();
        [PreserveSig] int CopyAllItems();
        [PreserveSig] int GetSampleFlags();
        [PreserveSig] int SetSampleFlags();
        [PreserveSig] int GetSampleTime();
        [PreserveSig] int SetSampleTime();
        [PreserveSig] int GetSampleDuration();
        [PreserveSig] int SetSampleDuration();
        [PreserveSig] int GetBufferCount(out int count);
        [PreserveSig] int GetBufferByIndex(int index, out IMFMediaBuffer? buffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer? buffer);
    }

    [ComImport]
    [Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(int streamIndex, out bool selected);
        [PreserveSig] int SetStreamSelection(int streamIndex, [MarshalAs(UnmanagedType.Bool)] bool selected);
        [PreserveSig] int GetNativeMediaType(int streamIndex, int mediaTypeIndex, out IMFMediaType? mediaType);
        [PreserveSig] int GetCurrentMediaType(int streamIndex, out IMFMediaType? mediaType);
        [PreserveSig] int SetCurrentMediaType(int streamIndex, IntPtr reserved, IMFMediaType mediaType);
        [PreserveSig] int SetCurrentPosition(ref Guid timeFormat, ref PropVariant position);
        [PreserveSig] int ReadSample(
            int streamIndex,
            int controlFlags,
            out int actualStreamIndex,
            out int streamFlags,
            out long timestamp,
            out IMFSample? sample);
        [PreserveSig] int Flush(int streamIndex);
        [PreserveSig] int GetServiceForStream();
        [PreserveSig] int GetPresentationAttribute(int streamIndex, ref Guid attribute, out PropVariant value);
    }

    private sealed class AudioBuffer
    {
        public IntPtr Data;
        public IntPtr HeaderPointer;
        public int Size;
        public bool Queued;
        public bool Prepared;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSecond;
        public uint AvgBytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct MmTime
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Value;
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutOpen(
        out IntPtr handle,
        uint device,
        ref WaveFormatEx format,
        IntPtr callback,
        IntPtr instance,
        uint flags);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutReset(IntPtr handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutPause(IntPtr handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutRestart(IntPtr handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutGetPosition(IntPtr handle, ref MmTime time, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutClose(IntPtr handle);
}
