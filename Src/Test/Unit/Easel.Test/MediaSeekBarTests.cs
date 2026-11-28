using System.Drawing;
using System.Windows.Forms;
using Easel.Visuals;
using VC = Easel.Visuals.Controls;

namespace Easel.Test;

/// <summary>The player-specific MediaSeekBar: its theme template parts and its pointer seek lifecycle.</summary>
[STATestClass]
public sealed class MediaSeekBarTests
{
    [TestMethod]
    public void MediaSeekBar_GetsTheBuiltInTemplateAndParts()
    {
        using var surface = new VisualHost { Size = new Size(240, 30), DpiScaleOverride = 1f };
        using var bar = new VC.MediaSeekBar { Width = 200d, Height = 24d };
        surface.Root = bar;
        Layout(surface, 240, 30);

        Assert.IsNotNull(bar.TemplateRoot, "the MediaSeekBar implicit style supplies the player template");
        Assert.IsNotNull(bar.GetTemplateChild<VisualElement>("PART_Track"), "PART_Track paints the full range");
        Assert.IsNotNull(bar.GetTemplateChild<VisualElement>("PART_Fill"), "PART_Fill paints the elapsed range");
        Assert.IsNotNull(bar.GetTemplateChild<VisualElement>("PART_Thumb"), "PART_Thumb is the draggable knob");
        Assert.IsNotNull(bar.GetTemplateChild<VisualElement>("PART_FocusRing"), "PART_FocusRing is the keyboard focus ring");
    }

    [TestMethod]
    public void MediaSeekBar_ClampsValueToItsRange()
    {
        using var bar = new VC.MediaSeekBar { Minimum = 0d, Maximum = 10d };

        bar.Value = 20d;
        Assert.AreEqual(10d, bar.Value, 0.0001d, "the value clamps at Maximum");

        bar.Value = -1d;
        Assert.AreEqual(0d, bar.Value, 0.0001d, "the value clamps at Minimum");
    }

    [TestMethod]
    public void MediaSeekBar_PointerDragRaisesTheSeekLifecycle()
    {
        using var surface = new VisualHost { Size = new Size(240, 30), DpiScaleOverride = 1f };
        using var bar = new VC.MediaSeekBar
        {
            Width = 200d,
            Height = 24d,
            Minimum = 0d,
            Maximum = 100d,
            HorizontalAlignment = Easel.Controls.HorizontalAlignment.Left,
            VerticalAlignment = Easel.Controls.VerticalAlignment.Top,
        };
        surface.Root = bar;
        Layout(surface, 240, 30);

        var started = 0;
        var changed = 0;
        var completed = 0;
        bar.SeekStarted += (_, _) => started++;
        bar.ValueChanged += (_, _) => changed++;
        bar.SeekCompleted += (_, _) => completed++;

        Assert.IsTrue(surface.ProcessPointerDown(new PointF(180f, 12f), MouseButtons.Left));
        Assert.AreEqual(1, started, "a press starts one seek");
        Assert.IsTrue(bar.IsDragging);
        Assert.IsTrue(bar.Value > 80d, "the press jumps to the pointer position");

        Assert.IsTrue(surface.ProcessPointerMove(new PointF(60f, 12f)));
        surface.ProcessPointerUp(new PointF(60f, 12f), MouseButtons.Left);

        Assert.AreEqual(1, completed, "the release completes one seek");
        Assert.IsFalse(bar.IsDragging);
        Assert.IsTrue(changed >= 2, "press and move each raise ValueChanged");
        Assert.IsTrue(
            bar.Value > 20d && bar.Value < 40d,
            $"the release keeps the dragged position; value={bar.Value:0.###}");
    }

    [TestMethod]
    public void MediaSeekBar_LostCaptureEndsTheDragInsteadOfHovering()
    {
        using var surface = new VisualHost { Size = new Size(240, 30), DpiScaleOverride = 1f };
        using var bar = new VC.MediaSeekBar
        {
            Width = 200d,
            Height = 24d,
            Minimum = 0d,
            Maximum = 100d,
            HorizontalAlignment = Easel.Controls.HorizontalAlignment.Left,
            VerticalAlignment = Easel.Controls.VerticalAlignment.Top,
        };
        surface.Root = bar;
        Layout(surface, 240, 30);

        var completed = 0;
        bar.SeekCompleted += (_, _) => completed++;

        Assert.IsTrue(surface.ProcessPointerDown(new PointF(180f, 12f), MouseButtons.Left));
        surface.ProcessPointerMove(new PointF(160f, 12f));
        Assert.IsTrue(bar.IsDragging);

        // 捕获被别的窗口夺走：释放事件不会再来；之后的移动不是拖动。
        surface.CancelPointerGesture();
        var dragged = bar.Value;

        surface.ProcessPointerMove(new PointF(20f, 12f));

        Assert.IsFalse(bar.IsDragging, "a move without the left button must end the lost-capture drag");
        Assert.AreEqual(1, completed, "the lost capture still completes the seek once");
        Assert.AreEqual(dragged, bar.Value, 0.0001d, "hovering after capture loss must not move the value");
    }

    private static void Layout(VisualHost surface, int width, int height)
    {
        using var bitmap = new Bitmap(1, 1);
        using var graphics = Graphics.FromImage(bitmap);
        surface.RenderTo(graphics, new Size(width, height));
    }
}
