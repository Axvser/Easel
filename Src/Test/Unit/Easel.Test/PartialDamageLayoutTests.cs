using System.Drawing;
using System.Reflection;
using Easel.Visuals;
using VC = Easel.Visuals.Controls;

namespace Easel.Test;

/// <summary>
/// Canvas-local moves and the window paint damage regions: a moved child must not re-layout the rest of
/// the page, and disjoint damage rectangles must cull visuals outside every one of them.
/// </summary>
[TestClass]
public sealed class PartialDamageLayoutTests
{
    [TestMethod]
    public void MovingOrResizingACanvasChild_DoesNotReMeasureOrArrangeSiblings()
    {
        using var host = new VisualHost { Size = new Size(400, 300), DpiScaleOverride = 1f };
        var root = new CountingPanel { Width = 400, Height = 300 };
        var canvas = new VC.Canvas { Width = 200, Height = 300 };
        var child = new VC.Border { Width = 60, Height = 40, Background = Color.White };
        canvas.Add(child);
        var sibling = new CountingElement { Width = 200, Height = 300 };
        root.Add(canvas);
        root.Add(sibling);
        host.Root = root;
        Layout(host, 400, 300);

        var layoutUpdated = 0;
        host.LayoutUpdated += (_, _) => layoutUpdated++;
        var siblingMeasures = sibling.MeasureCount;
        var siblingArranges = sibling.ArrangeCount;
        var fullLayouts = host.LayoutPass;

        VC.Canvas.SetLeft(child, 80);
        VC.Canvas.SetTop(child, 50);
        host.FindElementAt(new PointF(1f, 1f));

        Assert.AreEqual(80f, child.Bounds.X, 0.01f, "the canvas child moves to its new left");
        Assert.AreEqual(50f, child.Bounds.Y, 0.01f, "the canvas child moves to its new top");
        Assert.AreEqual(fullLayouts, host.LayoutPass, "moving inside a canvas must not run a full page layout");
        Assert.AreEqual(siblingMeasures, sibling.MeasureCount, "a canvas child move must not re-measure siblings");
        Assert.AreEqual(siblingArranges, sibling.ArrangeCount, "a canvas child move must not re-arrange siblings");
        Assert.IsTrue(layoutUpdated > 0, "boundary layout still raises LayoutUpdated for slot/overlay sync");

        siblingMeasures = sibling.MeasureCount;
        siblingArranges = sibling.ArrangeCount;
        child.Width = 120;
        host.FindElementAt(new PointF(1f, 1f));

        Assert.AreEqual(120f, child.Bounds.Width, 0.01f, "the child takes the new width");
        Assert.AreEqual(fullLayouts, host.LayoutPass, "resizing inside a canvas must not run a full page layout");
        Assert.AreEqual(siblingMeasures, sibling.MeasureCount, "a canvas child resize must not re-measure siblings");
        Assert.AreEqual(siblingArranges, sibling.ArrangeCount, "a canvas child resize must not re-arrange siblings");
    }

    [TestMethod]
    public void ResizingInsideANestedCanvas_DamagesOnlyTheCanvasArea()
    {
        using var host = new VisualHost { Size = new Size(600, 300), DpiScaleOverride = 1f };
        var outer = new VC.Canvas { Width = 600, Height = 300 };
        var clipped = new VC.Border { Width = 300, Height = 300, Clip = new RectangleF(0f, 0f, 300f, 300f) };
        var inner = new VC.Canvas { Width = 300, Height = 300 };
        var child = new VC.Border { Width = 60, Height = 40, Background = Color.White };
        VC.Canvas.SetLeft(clipped, 200);
        VC.Canvas.SetTop(clipped, 0);
        inner.Add(child);
        clipped.Add(inner);
        outer.Add(clipped);
        host.Root = outer;
        Layout(host, 600, 300);

        var damageFullField = typeof(VisualHost).GetField("_damageFull", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var damageField = typeof(VisualHost).GetField("_damage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        damageFullField.SetValue(host, false);
        damageField.SetValue(host, Rectangle.Empty);

        child.Width = 120;
        host.FindElementAt(new PointF(1f, 1f));

        Assert.AreEqual(120f, child.Bounds.Width, 0.01f);
        Assert.IsFalse((bool)damageFullField.GetValue(host)!, "a child resize inside a canvas does not dirty the whole window");
        var damage = (Rectangle)damageField.GetValue(host)!;
        Assert.IsTrue(damage.Width > 0, "the canvas area is marked dirty");
        Assert.IsTrue(damage.X >= 199, $"the damage stays inside the canvas starting at x=200 (got x={damage.X})");
    }

    [TestMethod]
    public void ClipViewportElementLayoutChange_DamagesOnlyItsVisibleClip()
    {
        using var host = new VisualHost { Size = new Size(600, 300), DpiScaleOverride = 1f };
        var root = new VC.StackPanel { Width = 600, Height = 300, Orientation = Orientation.Horizontal };
        var spacer = new VC.Border { Width = 200, Height = 300 };
        var clipped = new VC.Border { Width = 300, Height = 300, Clip = new RectangleF(0f, 0f, 300f, 300f) };
        var canvas = new VC.Canvas { Width = 300, Height = 300 };
        clipped.Add(canvas);
        root.Add(spacer);
        root.Add(clipped);
        host.Root = root;
        Layout(host, 600, 300);

        var damageFullField = typeof(VisualHost).GetField("_damageFull", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var damageField = typeof(VisualHost).GetField("_damage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        damageFullField.SetValue(host, false);
        damageField.SetValue(host, Rectangle.Empty);
        var layoutsBefore = host.LayoutPass;

        host.Root = root;
        canvas.Width = 320;
        host.FindElementAt(new PointF(1f, 1f));

        Assert.AreNotEqual(layoutsBefore, host.LayoutPass, "a clipped content size change still runs the full layout chain");
        Assert.IsFalse((bool)damageFullField.GetValue(host)!, "the clipped viewport keeps the damage local");
        var damage = (Rectangle)damageField.GetValue(host)!;
        Assert.IsTrue(damage.X >= 199, $"the damage stays inside the clipped pane (got x={damage.X})");
    }

    [TestMethod]
    public void MovingACanvasChild_RepaintsOnlyTheOldAndNewRectangles()
    {
        using var host = new VisualHost { Size = new Size(400, 300), DpiScaleOverride = 1f };
        var canvas = new VC.Canvas { Width = 400, Height = 300 };
        var moved = new CountingElement { Width = 40, Height = 40 };
        var far = new CountingElement { Width = 40, Height = 40 };
        VC.Canvas.SetLeft(moved, 10);
        VC.Canvas.SetTop(moved, 10);
        VC.Canvas.SetLeft(far, 330);
        VC.Canvas.SetTop(far, 240);
        canvas.Add(moved);
        canvas.Add(far);
        host.Root = canvas;

        using var bitmap = new Bitmap(400, 300);
        using var graphics = Graphics.FromImage(bitmap);
        host.RenderTo(graphics, new Size(400, 300));
        host.RenderTo(graphics, new Size(400, 300));

        var movedBefore = moved.RenderCount;
        var farBefore = far.RenderCount;
        VC.Canvas.SetLeft(moved, 90);
        VC.Canvas.SetTop(moved, 60);
        host.RenderTo(graphics, new Size(400, 300));

        Assert.AreEqual(movedBefore + 1, moved.RenderCount, "the moved child repaints in its new position");
        Assert.AreEqual(farBefore, far.RenderCount, "a distant child stays outside the local damage rectangles");
    }

    [TestMethod]
    public void UnboundedVisualWithExplicitDamageBounds_IsCulledOutsideThem()
    {
        using var host = new VisualHost { Size = new Size(400, 200), DpiScaleOverride = 1f };
        var canvas = new VC.Canvas { Width = 400, Height = 200 };
        var huge = new ExplicitBoundsElement
        {
            Width = 400,
            Height = 200,
            UnboundedHitTest = true,
            DamageBounds = new RectangleF(10f, 10f, 40f, 40f),
        };
        canvas.Add(huge);
        host.Root = canvas;

        var method = typeof(VisualHost).GetMethod("RenderPhysical", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, "VisualHost.RenderPhysical exists");

        using var bitmap = new Bitmap(400, 200);
        using var graphics = Graphics.FromImage(bitmap);
        method!.Invoke(host, new object[] { graphics, new Rectangle(300, 100, 60, 60) });
        Assert.AreEqual(0, huge.RenderCount, "damage outside the explicit bounds skips the unbounded visual");

        method.Invoke(host, new object[] { graphics, new Rectangle(0, 0, 60, 60) });
        Assert.AreEqual(1, huge.RenderCount, "damage overlapping the explicit bounds renders the visual");
    }

    [TestMethod]
    public void Viewbox_ResizingTheBoxReusesTheFixedChildMeasure()
    {
        using var host = new VisualHost { Size = new Size(400, 300), DpiScaleOverride = 1f };
        var viewbox = new VC.Viewbox { Width = 200, Height = 200 };
        var child = new CountingElement { Width = 100, Height = 50 };
        viewbox.Child = child;
        host.Root = viewbox;
        Layout(host, 400, 300);

        var measures = child.MeasureCount;
        var arranges = child.ArrangeCount;
        viewbox.Width = 120;
        viewbox.Height = 120;
        host.FindElementAt(new PointF(1f, 1f));

        Assert.AreEqual(measures, child.MeasureCount, "a fixed-size Viewbox child keeps its measurement cache across box resizes");
        Assert.AreEqual(arranges, child.ArrangeCount, "the child slot stays at the design size");
        Assert.AreEqual(1.2f, child.Transform.Elements[0], 0.001f, "the transform follows the new box size");
    }

    [TestMethod]
    public void WindowPaint_ReusesTheBackgroundBrushAcrossFrames()
    {
        using var host = new VisualHost { Size = new Size(200, 120), DpiScaleOverride = 1f };
        host.Root = new VC.Border { Width = 200, Height = 120, Background = Color.White };
        using var bitmap = new Bitmap(200, 120);
        using var graphics = Graphics.FromImage(bitmap);
        var onPaint = typeof(VisualHost).GetMethod("OnPaint", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var brushField = typeof(VisualHost).GetField("_paintBackgroundBrush", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var firstArgs = new PaintEventArgs(graphics, new Rectangle(0, 0, 200, 120));
        try { onPaint.Invoke(host, new object[] { firstArgs }); } finally { firstArgs.Dispose(); }
        var first = brushField.GetValue(host);
        Assert.IsNotNull(first, "the first window paint creates the background brush");

        var secondArgs = new PaintEventArgs(graphics, new Rectangle(0, 0, 200, 120));
        try { onPaint.Invoke(host, new object[] { secondArgs }); } finally { secondArgs.Dispose(); }
        Assert.AreSame(first, brushField.GetValue(host), "steady frames reuse the same background brush");

        host.BackColor = Color.Black;
        Assert.IsNull(brushField.GetValue(host), "changing BackColor drops the cached brush");
    }

    private static void Layout(VisualHost host, int width, int height)
    {
        using var bitmap = new Bitmap(1, 1);
        using var graphics = Graphics.FromImage(bitmap);
        host.RenderTo(graphics, new Size(width, height));
    }

    private sealed class CountingPanel : VC.StackPanel
    {
        public int MeasureCount { get; private set; }
        public int ArrangeCount { get; private set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            MeasureCount++;
            return base.MeasureOverride(availableSize);
        }

        protected override void ArrangeOverride(Size finalSize)
        {
            ArrangeCount++;
            base.ArrangeOverride(finalSize);
        }
    }

    private sealed class ExplicitBoundsElement : CountingElement
    {
        public RectangleF DamageBounds { get; set; }

        protected override RectangleF GetInvalidationBounds() => DamageBounds;
    }

    private class CountingElement : VisualElement
    {
        public int MeasureCount { get; private set; }
        public int ArrangeCount { get; private set; }
        public int RenderCount { get; private set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            MeasureCount++;
            return base.MeasureOverride(availableSize);
        }

        protected override void ArrangeOverride(Size finalSize)
        {
            ArrangeCount++;
            base.ArrangeOverride(finalSize);
        }

        protected override void RenderContent(Graphics graphics) => RenderCount++;
    }
}
