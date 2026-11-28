namespace Gallery.Views.Cards;

/// <summary>A real video page: the built-in <see cref="Easel.Visuals.Controls.VideoView"/> and its default theme template.</summary>
public sealed partial class VideoPlayerView : ThemedDockPanel
{
    /// <summary>Creates the page and opens the embedded clip.</summary>
    public VideoPlayerView()
    {
        InitializeComponent();
        videoView.Source = MediaAssets.Resolve("aurora-drift.mp4");
    }
}
