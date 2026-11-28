using System.Drawing;
using Easel.Visuals;
using VC = Easel.Visuals.Controls;

namespace Easel.Test;

/// <summary>The built-in VideoView: its theme template parts and its transport surface.</summary>
[STATestClass]
public sealed class VideoViewTests
{
    [TestMethod]
    public void VideoView_GetsTheBuiltInTemplateAndParts()
    {
        using var surface = new VisualHost { Size = new Size(480, 360), DpiScaleOverride = 1f };
        using var view = new VC.VideoView { Width = 440d, Height = 320d };
        surface.Root = view;
        Layout(surface, 480, 360);

        Assert.IsNotNull(view.TemplateRoot, "the VideoView implicit style supplies the transport template");
        Assert.IsNotNull(view.GetTemplateChild<VisualElement>("PART_Transport"), "PART_Transport is the semi-transparent bottom transport");
        Assert.IsNotNull(view.GetTemplateChild<VC.Button>("PART_BigPlay"), "PART_BigPlay is the paused-state play button");
        Assert.IsNotNull(view.GetTemplateChild<VC.Button>("PART_PlayPause"), "PART_PlayPause is the play/pause button");
        Assert.IsNotNull(view.GetTemplateChild<VC.Button>("PART_Rewind"), "PART_Rewind skips back 10 seconds");
        Assert.IsNotNull(view.GetTemplateChild<VC.Button>("PART_Forward"), "PART_Forward skips ahead 10 seconds");
        Assert.IsNotNull(view.GetTemplateChild<VC.MediaSeekBar>("PART_Seek"), "PART_Seek is the player seek bar");
        Assert.IsNotNull(view.GetTemplateChild<VC.TextBlock>("PART_Position"), "PART_Position shows elapsed time");
        Assert.IsNotNull(view.GetTemplateChild<VC.TextBlock>("PART_Duration"), "PART_Duration shows total time");
        Assert.IsNotNull(view.GetTemplateChild<VC.MediaSeekBar>("PART_Volume"), "PART_Volume controls the audio level");
    }

    [TestMethod]
    public void VideoView_PlayPauseWorksWithoutASource()
    {
        using var view = new VC.VideoView();
        Assert.IsFalse(view.IsPlaying);

        view.Play();
        Assert.IsTrue(view.IsPlaying);

        view.Pause();
        Assert.IsFalse(view.IsPlaying);

        view.Stop();
        Assert.IsFalse(view.IsPlaying);
    }

    [TestMethod]
    public void VideoView_PositionAndVolumeClampToTheirRanges()
    {
        using var view = new VC.VideoView();

        view.Position = TimeSpan.FromSeconds(-3);
        Assert.IsTrue(view.Position >= TimeSpan.Zero, "a negative seek clamps to the start");

        view.Volume = 2d;
        Assert.AreEqual(1d, view.Volume, 0.0001, "volume clamps at 1");

        view.Volume = -1d;
        Assert.AreEqual(0d, view.Volume, 0.0001, "volume clamps at 0");

        view.Volume = double.NaN;
        Assert.IsFalse(double.IsNaN(view.Volume), "a NaN volume coerces to a usable level");
    }

    [TestMethod]
    public void VideoView_EmptySourceDoesNotStartPlayback()
    {
        using var view = new VC.VideoView { Source = string.Empty };
        Assert.AreEqual(string.Empty, view.Source);
        Assert.IsFalse(view.IsPlaying);
    }

    private static void Layout(VisualHost surface, int width, int height)
    {
        using var bitmap = new Bitmap(1, 1);
        using var graphics = Graphics.FromImage(bitmap);
        surface.RenderTo(graphics, new Size(width, height));
    }
}
