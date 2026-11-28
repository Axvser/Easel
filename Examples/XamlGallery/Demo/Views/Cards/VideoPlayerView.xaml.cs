using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Media;
using Demo.Services;
using Timer = System.Windows.Forms.Timer;

namespace Demo.Views.Cards;

/// <summary>A real video page: the shared WPF MediaElement hosted in the single native island, XAML transport controls.</summary>
public sealed partial class VideoPlayerView : ThemedDockPanel
{
    private readonly Timer _timer = new() { Interval = 60 };
    private MediaElement? _video;
    private bool _updatingFromVideo;
    private bool _mediaStarted;

    /// <summary>Creates the page, attaches the shared media host and starts polling playback state.</summary>
    public VideoPlayerView()
    {
        InitializeComponent();

        VideoMediaHost.Attach(videoHost);
        _video = VideoMediaHost.Media;
        if (_video is { } video)
        {
            video.MediaOpened += OnMediaOpened;
            video.MediaEnded += OnMediaEnded;
            video.MediaFailed += OnMediaFailed;
        }

        _mediaStarted = VideoMediaHost.IsStarted;
        RefreshFromMedia();
        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    // 媒体管线启动会把页面首帧拖慢；第一次 Tick 在页面画出后打开媒体，宿主先就位。
    private void StartMedia()
    {
        _mediaStarted = true;
        _timer.Interval = 200;
        VideoMediaHost.Start(MediaAssets.Resolve("aurora-drift.mp4"));
        playButton.Text = "Pause";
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
                video.MediaEnded -= OnMediaEnded;
                video.MediaFailed -= OnMediaFailed;
            }

            VideoMediaHost.Detach(videoHost);
            _video = null;
        }

        base.Dispose(disposing);
    }

    // 复用一个已经打开过的媒体：新页面的标签和滑块要直接取当前状态，不能等 MediaOpened。
    private void RefreshFromMedia()
    {
        if (_video is not { NaturalDuration.HasTimeSpan: true } video)
        {
            playButton.Text = "Play";
            return;
        }

        var total = video.NaturalDuration.TimeSpan;
        var position = video.Position > total ? total : video.Position;
        _updatingFromVideo = true;
        seekSlider.Value = total.TotalSeconds <= 0d ? 0d : position.TotalSeconds / total.TotalSeconds * 100d;
        _updatingFromVideo = false;
        positionText.Text = Format(position);
        durationText.Text = Format(total);
        playButton.Text = VideoMediaHost.WantsPlayback ? "Pause" : "Play";
    }

    private void OnMediaOpened(object? sender, RoutedEventArgs e)
    {
        if (_video is not { } video)
        {
            return;
        }

        durationText.Text = Format(video.NaturalDuration.HasTimeSpan
            ? video.NaturalDuration.TimeSpan
            : TimeSpan.Zero);
        if (VideoMediaHost.WantsPlayback)
        {
            VideoMediaHost.Play();
            playButton.Text = "Pause";
        }
        else
        {
            VideoMediaHost.Pause();
            playButton.Text = "Play";
        }
    }

    private void OnMediaEnded(object? sender, RoutedEventArgs e)
    {
        VideoMediaHost.Pause();
        playButton.Text = "Play";
        if (_video is { } video)
        {
            video.Position = video.NaturalDuration.HasTimeSpan ? video.NaturalDuration.TimeSpan : TimeSpan.Zero;
        }
    }

    private void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        playButton.Text = "Unavailable";
        positionText.Text = e.ErrorException?.GetType().Name ?? "media error";
    }

    private void OnPlayClicked(object? sender, EventArgs e)
    {
        if (_video is not { } video)
        {
            return;
        }

        if (VideoMediaHost.WantsPlayback && video.CanPause)
        {
            VideoMediaHost.Pause();
            playButton.Text = "Play";
            return;
        }

        if (video.NaturalDuration.HasTimeSpan && video.Position >= video.NaturalDuration.TimeSpan)
        {
            video.Position = TimeSpan.Zero;
        }

        VideoMediaHost.Play();
        playButton.Text = "Pause";
    }

    private void OnSeekChanged(object? sender, EventArgs e)
    {
        if (_updatingFromVideo || _video is not { NaturalDuration.HasTimeSpan: true } video || seekSlider is null)
        {
            return;
        }

        var target = TimeSpan.FromSeconds(video.NaturalDuration.TimeSpan.TotalSeconds * (seekSlider.Value / 100d));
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

        if (_video is not { NaturalDuration.HasTimeSpan: true } video)
        {
            return;
        }

        var total = video.NaturalDuration.TimeSpan;
        var position = video.Position > total ? total : video.Position;
        _updatingFromVideo = true;
        seekSlider.Value = total.TotalSeconds <= 0d ? 0d : position.TotalSeconds / total.TotalSeconds * 100d;
        _updatingFromVideo = false;
        positionText.Text = Format(position);
        durationText.Text = Format(total);

        if (VideoMediaHost.WantsPlayback && position >= total - TimeSpan.FromMilliseconds(250d))
        {
            VideoMediaHost.Pause();
            playButton.Text = "Play";
        }
    }

    private static string Format(TimeSpan value)
        => $"{(int)value.TotalMinutes}:{value.Seconds:00}";
}
