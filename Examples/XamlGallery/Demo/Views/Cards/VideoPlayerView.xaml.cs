using System.Windows.Forms;
using Gallery.Controls;
using Timer = System.Windows.Forms.Timer;

namespace Gallery.Views.Cards;

/// <summary>A real video page: an Easel <see cref="VideoView"/> decoded by Media Foundation, with XAML transport controls.</summary>
public sealed partial class VideoPlayerView : ThemedDockPanel
{
    private readonly Timer _timer = new() { Interval = 60 };
    private VideoView? _video;
    private bool _updatingFromVideo;
    private bool _mediaStarted;

    /// <summary>Creates the page, schedules the embedded clip and starts polling playback state.</summary>
    public VideoPlayerView()
    {
        InitializeComponent();

        _video = videoView;
        _video.MediaOpened += OnMediaOpened;
        _video.PlaybackEnded += OnPlaybackEnded;
        _video.MediaFailed += OnMediaFailed;
        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    // 媒体管线启动会把页面首帧拖慢；第一次 Tick 在页面画出后打开媒体，宿主先就位。
    private void StartMedia()
    {
        _mediaStarted = true;
        _timer.Interval = 200;
        if (_video is { } video)
        {
            video.Volume = 0.75f;
            video.Open(MediaAssets.Resolve("aurora-drift.mp4"));
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
            if (_video is { } video)
            {
                video.MediaOpened -= OnMediaOpened;
                video.PlaybackEnded -= OnPlaybackEnded;
                video.MediaFailed -= OnMediaFailed;
                video.Stop();
            }

            _video = null;
        }

        base.Dispose(disposing);
    }

    private void OnMediaOpened(object? sender, EventArgs e)
    {
        if (_video is not { } video)
        {
            return;
        }

        durationText.Text = Format(video.Duration);
        video.Play();
        playButton.Text = "Pause";
    }

    private void OnPlaybackEnded(object? sender, EventArgs e)
    {
        playButton.Text = "Play";
        if (_video is not { } video)
        {
            return;
        }

        _updatingFromVideo = true;
        seekSlider.Value = 100d;
        _updatingFromVideo = false;
        positionText.Text = Format(video.Duration);
    }

    private void OnMediaFailed(object? sender, string message)
    {
        playButton.Text = "Unavailable";
        positionText.Text = message;
    }

    private void OnPlayClicked(object? sender, EventArgs e)
    {
        if (_video is not { } video)
        {
            return;
        }

        if (video.IsPlaying)
        {
            video.Pause();
            playButton.Text = "Play";
            return;
        }

        if (video.Duration > TimeSpan.Zero && video.Position >= video.Duration)
        {
            video.Position = TimeSpan.Zero;
        }

        video.Play();
        playButton.Text = "Pause";
    }

    private void OnSeekChanged(object? sender, EventArgs e)
    {
        if (_updatingFromVideo || _video is not { } video || seekSlider is null || video.Duration <= TimeSpan.Zero)
        {
            return;
        }

        var target = TimeSpan.FromSeconds(video.Duration.TotalSeconds * (seekSlider.Value / 100d));
        video.Position = target;
        positionText.Text = Format(target);
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (!_mediaStarted)
        {
            StartMedia();
            return;
        }

        if (_video is not { } video || video.Duration <= TimeSpan.Zero)
        {
            return;
        }

        var total = video.Duration;
        var position = video.Position;
        if (position > total)
        {
            position = total;
        }

        _updatingFromVideo = true;
        seekSlider.Value = total.TotalSeconds <= 0d ? 0d : position.TotalSeconds / total.TotalSeconds * 100d;
        _updatingFromVideo = false;
        positionText.Text = Format(position);
        durationText.Text = Format(total);

        if (video.IsPlaying && position >= total - TimeSpan.FromMilliseconds(250d))
        {
            playButton.Text = "Play";
        }
    }

    private static string Format(TimeSpan value)
        => $"{(int)value.TotalMinutes}:{value.Seconds:00}";
}
