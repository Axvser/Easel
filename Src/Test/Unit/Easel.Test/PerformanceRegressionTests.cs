using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Easel.Visuals;
using Shapes = Easel.Visuals.Controls.Shapes;
using VC = Easel.Visuals.Controls;

namespace Easel.Test;

/// <summary>
/// Allocation budgets on the per-pointer and per-frame hot paths. Each test warms the thread-static buffers
/// before measuring the current thread's allocation delta, so a regression that reintroduces a temporary list,
/// a cloned matrix, a point array or a per-paint GDI+ path fails the budget.
/// </summary>
[STATestClass]
public sealed class PerformanceRegressionTests
{
    [TestMethod]
    public void CoordinateHelpers_DoNotAllocatePerCallOnATransformedTree()
    {
        using var host = new VisualHost { Size = new Size(800, 600), DpiScaleOverride = 1f };
        var root = new VC.StackPanel();
        var parent = new VC.Border
        {
            Width = 400,
            Height = 300,
            Transform = new Matrix(1f, 0.2f, -0.1f, 1f, 120f, 80f),
        };
        var child = new VC.Border { Width = 100, Height = 60 };
        parent.Child = child;
        root.Add(parent);
        host.Root = root;
        Render(host);

        for (var index = 0; index < 32; index++)
        {
            _ = child.PointToSurface(new PointF(10f, 10f));
            _ = child.PointFromSurface(child.PointToSurface(new PointF(10f, 10f)));
            _ = child.AbsoluteBounds;
            _ = host.FindElementAt(new PointF(150f, 150f));
        }

        const int iterations = 256;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++) _ = child.PointToSurface(new PointF(10f, 10f));
        var pointToBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++) _ = child.PointFromSurface(new PointF(150f, 150f));
        var pointFromBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++) _ = child.AbsoluteBounds;
        var boundsBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++) _ = host.FindElementAt(new PointF(150f, 150f));
        var hitBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.IsTrue(pointToBytes <= 128, $"PointToSurface allocated {pointToBytes} bytes for {iterations} calls");
        Assert.IsTrue(boundsBytes <= 128, $"AbsoluteBounds allocated {boundsBytes} bytes for {iterations} calls");
        // 逆变换只保留 Matrix.Elements 的一次拷贝（48B）；旧的 Matrix.Clone + 点数组约为 144B/次。
        Assert.IsTrue(pointFromBytes <= iterations * 64L, $"PointFromSurface allocated {pointFromBytes} bytes for {iterations} calls");
        Assert.IsTrue(hitBytes <= iterations * 52L, $"FindElementAt allocated {hitBytes} bytes for {iterations} calls");

        // 行为断言：手工逆变换与正变换互逆，四角包围盒与顶点映射一致。
        var roundTrip = child.PointFromSurface(child.PointToSurface(new PointF(37f, 19f)));
        Assert.AreEqual(37f, roundTrip.X, 0.01f);
        Assert.AreEqual(19f, roundTrip.Y, 0.01f);
        var bounds = child.AbsoluteBounds;
        var topLeft = child.PointToSurface(new PointF(0f, 0f));
        var topRight = child.PointToSurface(new PointF(child.Bounds.Width, 0f));
        var bottomLeft = child.PointToSurface(new PointF(0f, child.Bounds.Height));
        var bottomRight = child.PointToSurface(new PointF(child.Bounds.Width, child.Bounds.Height));
        Assert.AreEqual(
            0f,
            Math.Max(Math.Max(topLeft.X, topRight.X), Math.Max(bottomLeft.X, bottomRight.X)) - bounds.Right,
            0.01f);
        Assert.AreEqual(
            0f,
            Math.Min(Math.Min(topLeft.Y, topRight.Y), Math.Min(bottomLeft.Y, bottomRight.Y)) - bounds.Top,
            0.01f);
    }

    [TestMethod]
    public void PointerMove_DoesNotAllocateWhileTheHoverChainIsUnchanged()
    {
        using var host = new VisualHost { Size = new Size(400, 300), DpiScaleOverride = 1f };
        var root = new VC.StackPanel();
        var border = new VC.Button { Width = 200, Height = 120, Text = "Hit" };
        var entered = 0;
        var exited = 0;
        border.PointerEntered += (_, _) => entered++;
        border.PointerExited += (_, _) => exited++;
        root.Add(border);
        host.Root = root;
        Render(host, 400, 300);

        var inside = new PointF(border.Bounds.X + (border.Bounds.Width / 2f), border.Bounds.Y + (border.Bounds.Height / 2f));
        for (var index = 0; index < 8; index++) host.ProcessPointerMove(inside);
        Assert.AreEqual(1, entered, "moving inside the same target enters it once");
        Assert.AreEqual(0, exited);

        const int iterations = 1000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++) host.ProcessPointerMove(inside);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // 每个事件仍需要一个 VisualPointerEventArgs；悬停链检查、命中与坐标换算不得再分配。
        Assert.IsTrue(bytes <= iterations * 104L, $"steady pointer move allocated {bytes} bytes for {iterations} calls");

        host.ProcessPointerMove(new PointF(350f, 250f));
        Assert.AreEqual(1, exited, "leaving the target still raises one exit");
        host.ProcessPointerMove(inside);
        Assert.AreEqual(2, entered, "re-entering raises another enter");
    }

    [TestMethod]
    public void ChromePainting_ReusesPathsAcrossFullFrames()
    {
        using var host = new VisualHost { Size = new Size(1000, 700), DpiScaleOverride = 1f };
        var root = new VC.StackPanel();
        for (var index = 0; index < 30; index++) root.Add(new VC.Button { Text = "B" + index, Width = 100, Height = 26 });
        host.Root = root;
        using var bitmap = new Bitmap(1000, 700, PixelFormat.Format32bppPArgb);
        using var graphics = Graphics.FromImage(bitmap);
        host.InvalidateSurface();
        host.RenderTo(graphics, new Size(1000, 700));
        host.InvalidateSurface();
        host.RenderTo(graphics, new Size(1000, 700));

        const int frames = 10;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < frames; frame++)
        {
            host.InvalidateSurface();
            host.RenderTo(graphics, new Size(1000, 700));
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        // 每帧 30 张卡的圆角路径原先每张新建两枚 GraphicsPath（约 2KB/帧）；复用后只剩零碎状态缓存。
        Assert.IsTrue(bytes / frames <= 512, $"full frame allocated {bytes / frames} bytes per frame");
    }

    [TestMethod]
    public void VirtualizingStackPanel_ScrollArrangeReusesWindowBuffers()
    {
        using var panel = new VC.VirtualizingStackPanel
        {
            ItemExtent = 24d,
            ItemsSource = Enumerable.Range(0, 500).Select(static index => "Row " + index).ToArray(),
        };
        Layout(panel);

        for (var step = 0; step < 6; step++)
        {
            panel.SetVerticalOffset(100f + (step * 24f));
            Layout(panel);
        }

        const int iterations = 30;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var step = 0; step < iterations; step++)
        {
            panel.SetVerticalOffset(200f + (step * 24f));
            Layout(panel);
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(bytes / iterations <= 512, $"scroll arrange allocated {bytes / iterations} bytes per step");
    }

    [TestMethod]
    public void ShapeRendering_ReusesScratchPathsAndPensAcrossFrames()
    {
        using var host = new VisualHost { Size = new Size(400, 300), DpiScaleOverride = 1f };
        var root = new VC.StackPanel();
        var fill = new SolidColorBrush(Color.White);
        var stroke = new SolidColorBrush(Color.Black);
        root.Add(new Shapes.Rectangle { Width = 80, Height = 40, Fill = fill, Stroke = stroke, StrokeThickness = 2f });
        root.Add(new Shapes.Ellipse { Width = 80, Height = 40, Fill = fill, Stroke = stroke, StrokeThickness = 2f });
        root.Add(new Shapes.Line { Width = 80, Height = 40, X1 = 0f, Y1 = 0f, X2 = 80f, Y2 = 40f, Stroke = stroke, StrokeThickness = 2f });
        root.Add(new Shapes.Polygon
        {
            Points = [new PointF(0f, 0f), new PointF(40f, 0f), new PointF(20f, 30f)],
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = 2f,
        });
        root.Add(new Shapes.Path { Data = "M 0 0 L 30 0 L 30 20 Z", Fill = fill, Stroke = stroke, StrokeThickness = 2f });
        host.Root = root;
        Render(host, 400, 300);
        Render(host, 400, 300);

        const int frames = 10;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < frames; frame++)
        {
            host.InvalidateSurface();
            Render(host, 400, 300);
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(bytes / frames <= 512, $"shape frames allocated {bytes / frames} bytes per frame");
    }

    [TestMethod]
    public void ScrollBarDefaultChrome_ReusesArrowAndThumbPaths()
    {
        using var host = new VisualHost { Size = new Size(100, 300), DpiScaleOverride = 1f };
        var root = new VC.StackPanel();
        root.Add(new VC.ScrollBar { Width = 16, Height = 240, Maximum = 100, ViewportSize = 40, SmallChange = 10 });
        host.Root = root;
        Render(host, 100, 300);
        Render(host, 100, 300);

        const int frames = 10;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < frames; frame++)
        {
            host.InvalidateSurface();
            Render(host, 100, 300);
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(bytes / frames <= 512, $"scroll bar frames allocated {bytes / frames} bytes per frame");
    }

    [TestMethod]
    public void GeometryVisuals_ReuseScratchPathsAcrossFrames()
    {
        using var bitmap = new Bitmap(200, 200, PixelFormat.Format32bppPArgb);
        using var graphics = Graphics.FromImage(bitmap);
        var shape = new ShapeVisual
        {
            Bounds = new RectangleF(0f, 0f, 160f, 120f),
            Geometry = new GeometryGroup
            {
                Children =
                {
                    new RectangleGeometry { Rect = new RectangleF(4f, 4f, 80f, 60f), RadiusX = 8f, RadiusY = 8f },
                    new EllipseGeometry { Rect = new RectangleF(70f, 30f, 70f, 70f) },
                },
            },
            Fill = new SolidColorBrush(Color.FromArgb(80, 120, 180, 255)),
            Stroke = new Pen(Color.Black, 1.5f),
        };
        var batch = new CurveBatchVisual
        {
            Bounds = new RectangleF(0f, 0f, 160f, 120f),
            Stroke = new Pen(Color.FromArgb(180, 255, 255, 255), 1f),
        };
        for (var index = 0; index < 40; index++)
        {
            var y = 8f + (index * 2.5f);
            batch.Add(new PointF(0f, y), new PointF(50f, y - 6f), new PointF(110f, y + 6f), new PointF(160f, y));
        }

        shape.Render(graphics);
        batch.Render(graphics);
        shape.Render(graphics);
        batch.Render(graphics);

        const int frames = 10;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < frames; frame++)
        {
            shape.Render(graphics);
            batch.Render(graphics);
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(bytes / frames <= 512, $"geometry visual frames allocated {bytes / frames} bytes per frame");
    }

    [TestMethod]
    public void Viewbox_ReusesTransformMatricesAcrossArranges()
    {
        using var child = new VC.Border { Width = 100, Height = 50 };
        using var viewbox = new VC.Viewbox { Width = 400, Height = 400, Child = child };
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);

        for (var step = 0; step < 24; step++)
        {
            var side = step % 2 == 0 ? 200 : 300;
            viewbox.Measure(new Size(side, side));
            viewbox.Arrange(new RectangleF(0f, 0f, side, side));
            var matrix = child.GetValue(VisualElement.TransformProperty);
            Assert.IsNotNull(matrix, "the viewbox always attaches a transform");
            seen.Add(matrix!);
            var scale = Math.Min(side / 100f, side / 50f);
            var expectedX = (side - (100f * scale)) / 2f;
            var expectedY = (side - (50f * scale)) / 2f;
            var elements = ((Matrix)matrix!).Elements;
            Assert.AreEqual(scale, elements[0], 0.001f);
            Assert.AreEqual(scale, elements[3], 0.001f);
            Assert.AreEqual(expectedX, elements[4], 0.001f);
            Assert.AreEqual(expectedY, elements[5], 0.001f);
        }

        Assert.AreEqual(2, seen.Count, "arranges alternate between the two owned matrices");
        viewbox.Measure(new Size(300, 300));
        viewbox.Arrange(new RectangleF(0f, 0f, 300f, 300f));
        var steady = child.GetValue(VisualElement.TransformProperty);
        viewbox.Arrange(new RectangleF(0f, 0f, 300f, 300f));
        Assert.AreSame(steady, child.GetValue(VisualElement.TransformProperty), "an unchanged arrange keeps the matrix");
    }

    [TestMethod]
    public void BuiltInControls_ReuseNativeDrawingWrappersAcrossFrames()
    {
        using var host = new VisualHost { Size = new Size(420, 700), DpiScaleOverride = 1f };
        var root = new VC.StackPanel();
        root.Add(new VC.Calendar
        {
            Width = 300,
            Height = 240,
            DisplayMonth = new DateTime(2024, 5, 1),
            SelectedDate = new DateTime(2024, 5, 6),
        });
        root.Add(new VC.ComboBox
        {
            Width = 220,
            Height = 32,
            ItemsSource = new[] { "One", "Two" },
            SelectedIndex = 0,
        });
        root.Add(new VC.ToggleButton { Width = 60, Height = 32, IsChecked = true });
        root.Add(new VC.CheckBox { Width = 32, Height = 32, IsChecked = true });
        root.Add(new VC.RadioButton { Width = 32, Height = 32, IsChecked = true });
        root.Add(new VC.Slider { Width = 220, Height = 32, Value = 40 });
        root.Add(new VC.ProgressBar { Width = 220, Height = 16, Value = 50 });
        root.Add(new VC.DropZone { Width = 300, Height = 100, Title = "Drop", Detail = "here" });
        root.Add(new VC.VisualTitleBar { Width = 300, Height = 32, Title = "Title" });
        host.Root = root;
        Render(host, 420, 700);
        Render(host, 420, 700);

        const int frames = 10;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < frames; frame++)
        {
            host.InvalidateSurface();
            Render(host, 420, 700);
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(bytes / frames <= 640, $"built-in control frames allocated {bytes / frames} bytes per frame");
    }

    [TestMethod]
    public void Binding_IgnoresUnrelatedSourcePropertyChanges()
    {
        var model = new BindingNotificationProbe();
        using var text = new VC.TextBlock();
        text.SetBinding(VC.TextBlock.TextProperty, new Binding(nameof(BindingNotificationProbe.Name)) { Source = model });
        Assert.AreEqual("first", text.Text);
        var reads = model.NameReads;
        model.RaiseOther();
        Assert.AreEqual(reads, model.NameReads, "an unrelated source property must not re-read or reapply the binding");
        model.Name = "second";
        Assert.AreEqual("second", text.Text, "a matching property name still updates the target");
    }

    [TestMethod]
    public void ItemsControl_DisposesOldItemVisualsWhenItemsSourceChanges()
    {
        using var control = new DisposalProbeItemsControl { ItemsSource = new[] { "alpha", "beta" } };
        var first = (DisposalProbeItem)control.Items[0];
        control.ItemsSource = new[] { "gamma" };
        Assert.IsTrue(first.Disposed, "replacing ItemsSource disposes the previous row visuals");
        Assert.AreEqual(1, control.Items.Count);
    }

    private static void Render(VisualHost host, int width = 800, int height = 600)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var graphics = Graphics.FromImage(bitmap);
        host.RenderTo(graphics, new Size(width, height));
    }

    private static void Layout(VisualElement element)
    {
        element.Measure(new Size(400, 400));
        element.Arrange(new RectangleF(0f, 0f, 400f, 400f));
    }

    private sealed class BindingNotificationProbe : INotifyPropertyChanged
    {
        private string _name = "first";

        public int NameReads { get; private set; }

        public string Name
        {
            get
            {
                NameReads++;
                return _name;
            }
            set
            {
                if (_name == value) return;
                _name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }

        public void RaiseOther() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Other"));

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class DisposalProbeItem : VisualElement
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed |= disposing;
            base.Dispose(disposing);
        }
    }

    private sealed class DisposalProbeItemsControl : VC.ItemsControl
    {
        protected override VisualElement CreateItemContent(object? item) => new DisposalProbeItem();
    }
}
