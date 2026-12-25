using System.Drawing;
using System.Drawing.Drawing2D;

namespace Easel.Controls;

// 自绘控件共用的小工具：圆角路径与「底色 + 描边」的单一入口，避免每个控件各写一份 GDI+ 逻辑。
internal static class XamlDrawing
{
    // 原生子窗口不认 alpha：透明落到 fallback，半透明取不透明部分。
    public static Color ToOpaque(Color color, Color fallback)
    {
        if (color.A == 0)
        {
            return fallback;
        }

        return color.A == 255 ? color : Color.FromArgb(255, color.R, color.G, color.B);
    }

    public static GraphicsPath RoundedRectangle(RectangleF bounds, float radius)
        => RoundedRectangle(bounds, radius, radius);

    public static GraphicsPath RoundedRectangle(RectangleF bounds, float radiusX, float radiusY)
    {
        var path = new GraphicsPath();
        AppendRoundedRectangle(path, bounds, radiusX, radiusY);
        return path;
    }

    // 需要同时持有的路径最多两条；更深的嵌套退回新建，避免共享中的路径被 Reset。
    [ThreadStatic] private static GraphicsPath? s_rentedPath0;
    [ThreadStatic] private static GraphicsPath? s_rentedPath1;
    [ThreadStatic] private static bool s_rentedBusy0;
    [ThreadStatic] private static bool s_rentedBusy1;

    internal readonly struct PathLease : IDisposable
    {
        private readonly GraphicsPath? _path;
        private readonly int _slot;

        internal PathLease(GraphicsPath path, int slot)
        {
            _path = path;
            _slot = slot;
        }

        internal GraphicsPath Path => _path!;

        public void Dispose()
        {
            if (_path is null)
            {
                return;
            }

            if (_slot == 0)
            {
                _path.Reset();
                s_rentedBusy0 = false;
            }
            else if (_slot == 1)
            {
                _path.Reset();
                s_rentedBusy1 = false;
            }
            else
            {
                _path.Dispose();
            }
        }
    }

    internal static PathLease RentRoundedRectangle(RectangleF bounds, float radius)
        => RentRoundedRectangle(bounds, radius, radius);

    internal static PathLease RentPath()
    {
        GraphicsPath path;
        int slot;
        if (!s_rentedBusy0)
        {
            path = s_rentedPath0 ??= new GraphicsPath();
            s_rentedBusy0 = true;
            slot = 0;
        }
        else if (!s_rentedBusy1)
        {
            path = s_rentedPath1 ??= new GraphicsPath();
            s_rentedBusy1 = true;
            slot = 1;
        }
        else
        {
            path = new GraphicsPath();
            slot = -1;
        }

        path.Reset();
        return new PathLease(path, slot);
    }

    internal static PathLease RentRoundedRectangle(RectangleF bounds, float radiusX, float radiusY)
    {
        var lease = RentPath();
        AppendRoundedRectangle(lease.Path, bounds, radiusX, radiusY);
        return lease;
    }

    internal static void AppendRoundedRectangle(GraphicsPath path, RectangleF bounds, float radiusX, float radiusY)
    {
        if (bounds.Width <= 0f || bounds.Height <= 0f)
        {
            return;
        }

        var rx = Math.Min(Math.Max(0f, radiusX), bounds.Width / 2f);
        var ry = Math.Min(Math.Max(0f, radiusY), bounds.Height / 2f);
        if (rx <= 0f || ry <= 0f)
        {
            path.AddRectangle(bounds);
            return;
        }

        var diameterX = 2f * rx;
        var diameterY = 2f * ry;
        path.AddArc(bounds.X, bounds.Y, diameterX, diameterY, 180f, 90f);
        path.AddArc(bounds.Right - diameterX, bounds.Y, diameterX, diameterY, 270f, 90f);
        path.AddArc(bounds.Right - diameterX, bounds.Bottom - diameterY, diameterX, diameterY, 0f, 90f);
        path.AddArc(bounds.X, bounds.Bottom - diameterY, diameterX, diameterY, 90f, 90f);
        path.CloseFigure();
    }

    public static void PaintChrome(
        Graphics graphics,
        Rectangle bounds,
        Color background,
        Color borderBrush,
        Thickness borderThickness,
        float cornerRadius)
        => PaintChromeCore(
            graphics,
            bounds,
            borderThickness,
            cornerRadius,
            background.A > 0 ? background : null,
            borderBrush.A > 0 ? borderBrush : null,
            fillBrush: null,
            strokeBrush: null);

    // Brush 版单独命名：Brush 与 Color 之间有双向隐式转换，同名重载会二义。
    public static void PaintChromeWithBrushes(
        Graphics graphics,
        Rectangle bounds,
        Brush? background,
        Brush? borderBrush,
        Thickness borderThickness,
        float cornerRadius)
        => PaintChromeCore(
            graphics,
            bounds,
            borderThickness,
            cornerRadius,
            fillColor: null,
            strokeColor: null,
            fillBrush: background is { ApproximateColor.A: > 0 } fill ? fill : null,
            strokeBrush: borderBrush is { ApproximateColor.A: > 0 } stroke ? stroke : null);

    // 纯色走线程内的画笔池，非纯色笔刷交给它自己的 FillPath；两条路都不为每次绘制建委托。
    private static void PaintChromeCore(
        Graphics graphics,
        Rectangle bounds,
        Thickness borderThickness,
        float cornerRadius,
        Color? fillColor,
        Color? strokeColor,
        Brush? fillBrush,
        Brush? strokeBrush)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        // 外轮廓压到 -0.5：GDI+ 以像素中心取样，贴 0 画环会让左、上各占半像素、右、下被裁掉半像素。
        // bounds 可能不是从 (0,0) 开始（勾选块/开关轨道要在控件内居中），偏移也必须带上。
        var body = new RectangleF(bounds.X - 0.5f, bounds.Y - 0.5f, bounds.Width, bounds.Height);

        // 每帧每控件都画一次圆角路径：线程内复用两枚 GraphicsPath（重置后重填），重入时退回新建。
        var useScratch = !s_chromePathsBusy;
        var path = useScratch ? s_outerPath ??= new GraphicsPath() : new GraphicsPath();
        if (useScratch) s_chromePathsBusy = true;
        try
        {
            path.Reset();
            AppendRoundedRectangle(path, body, cornerRadius, cornerRadius);
            FillPath(graphics, path, fillColor, fillBrush);

            var left = Math.Max(0f, borderThickness.Left);
            var top = Math.Max(0f, borderThickness.Top);
            var right = Math.Max(0f, borderThickness.Right);
            var bottom = Math.Max(0f, borderThickness.Bottom);
            if ((strokeColor is null && strokeBrush is null) || (left <= 0f && top <= 0f && right <= 0f && bottom <= 0f))
            {
                return;
            }

            var inner = new RectangleF(
                body.X + left,
                body.Y + top,
                body.Width - left - right,
                body.Height - top - bottom);
            if (inner.Width <= 0f || inner.Height <= 0f)
            {
                FillPath(graphics, path, strokeColor, strokeBrush);
                return;
            }

            var inset = Math.Max(Math.Max(left, right), Math.Max(top, bottom));
            var innerPath = useScratch ? s_innerPath ??= new GraphicsPath() : new GraphicsPath();
            try
            {
                innerPath.Reset();
                AppendRoundedRectangle(innerPath, inner, Math.Max(0f, cornerRadius - inset), Math.Max(0f, cornerRadius - inset));
                path.FillMode = FillMode.Alternate;
                path.AddPath(innerPath, connect: false);
                FillPath(graphics, path, strokeColor, strokeBrush);
            }
            finally
            {
                if (!useScratch)
                {
                    innerPath.Dispose();
                }
            }
        }
        finally
        {
            if (useScratch)
            {
                s_chromePathsBusy = false;
            }
            else
            {
                path.Dispose();
            }
        }
    }

    [ThreadStatic] private static GraphicsPath? s_outerPath;
    [ThreadStatic] private static GraphicsPath? s_innerPath;
    [ThreadStatic] private static bool s_chromePathsBusy;

    internal static void FillPath(Graphics graphics, Color color, GraphicsPath path)
    {
        if (color.A == 0 || path.PointCount == 0)
        {
            return;
        }

        var brush = NativeBrushPool.Get(color, out var owns);
        try
        {
            graphics.FillPath(brush, path);
        }
        finally
        {
            if (owns)
            {
                brush.Dispose();
            }
        }
    }

    internal static void FillRectangle(Graphics graphics, Color color, RectangleF bounds)
        => FillRectangle(graphics, color, bounds.X, bounds.Y, bounds.Width, bounds.Height);

    internal static void FillRectangle(Graphics graphics, Color color, float x, float y, float width, float height)
    {
        if (color.A == 0 || width <= 0f || height <= 0f)
        {
            return;
        }

        var brush = NativeBrushPool.Get(color, out var owns);
        try
        {
            graphics.FillRectangle(brush, x, y, width, height);
        }
        finally
        {
            if (owns)
            {
                brush.Dispose();
            }
        }
    }

    internal static void FillEllipse(Graphics graphics, Color color, RectangleF bounds)
        => FillEllipse(graphics, color, bounds.X, bounds.Y, bounds.Width, bounds.Height);

    internal static void FillEllipse(Graphics graphics, Color color, float x, float y, float width, float height)
    {
        if (color.A == 0 || width <= 0f || height <= 0f)
        {
            return;
        }

        var brush = NativeBrushPool.Get(color, out var owns);
        try
        {
            graphics.FillEllipse(brush, x, y, width, height);
        }
        finally
        {
            if (owns)
            {
                brush.Dispose();
            }
        }
    }

    internal static void FillPolygon(Graphics graphics, Color color, PointF[] points)
    {
        if (color.A == 0 || points.Length < 3)
        {
            return;
        }

        var brush = NativeBrushPool.Get(color, out var owns);
        try
        {
            graphics.FillPolygon(brush, points);
        }
        finally
        {
            if (owns)
            {
                brush.Dispose();
            }
        }
    }

    internal static void DrawPath(
        Graphics graphics,
        Color color,
        float width,
        GraphicsPath path,
        LineJoin join = LineJoin.Miter,
        LineCap startCap = LineCap.Flat,
        LineCap endCap = LineCap.Flat,
        DashStyle dashStyle = DashStyle.Solid)
    {
        if (color.A == 0 || path.PointCount == 0)
        {
            return;
        }

        var pen = NativePenPool.Get(color, width, join, startCap, endCap, dashStyle, out var owns);
        try
        {
            graphics.DrawPath(pen, path);
        }
        finally
        {
            if (owns)
            {
                pen.Dispose();
            }
        }
    }

    internal static void DrawLine(
        Graphics graphics,
        Color color,
        float width,
        float x1,
        float y1,
        float x2,
        float y2,
        LineCap startCap = LineCap.Flat,
        LineCap endCap = LineCap.Flat,
        DashStyle dashStyle = DashStyle.Solid)
    {
        if (color.A == 0)
        {
            return;
        }

        var pen = NativePenPool.Get(color, width, LineJoin.Miter, startCap, endCap, dashStyle, out var owns);
        try
        {
            graphics.DrawLine(pen, x1, y1, x2, y2);
        }
        finally
        {
            if (owns)
            {
                pen.Dispose();
            }
        }
    }

    internal static void DrawLines(
        Graphics graphics,
        Color color,
        float width,
        PointF[] points,
        LineJoin join = LineJoin.Miter,
        LineCap startCap = LineCap.Flat,
        LineCap endCap = LineCap.Flat)
    {
        if (color.A == 0 || points.Length < 2)
        {
            return;
        }

        var pen = NativePenPool.Get(color, width, join, startCap, endCap, DashStyle.Solid, out var owns);
        try
        {
            graphics.DrawLines(pen, points);
        }
        finally
        {
            if (owns)
            {
                pen.Dispose();
            }
        }
    }

    internal static void DrawRectangle(
        Graphics graphics,
        Color color,
        float width,
        float x,
        float y,
        float rectangleWidth,
        float rectangleHeight,
        LineCap startCap = LineCap.Flat,
        LineCap endCap = LineCap.Flat,
        DashStyle dashStyle = DashStyle.Solid)
    {
        if (color.A == 0)
        {
            return;
        }

        var pen = NativePenPool.Get(color, width, LineJoin.Miter, startCap, endCap, dashStyle, out var owns);
        try
        {
            graphics.DrawRectangle(pen, x, y, rectangleWidth, rectangleHeight);
        }
        finally
        {
            if (owns)
            {
                pen.Dispose();
            }
        }
    }

    internal static void DrawEllipse(
        Graphics graphics,
        Color color,
        float width,
        float x,
        float y,
        float ellipseWidth,
        float ellipseHeight)
    {
        if (color.A == 0)
        {
            return;
        }

        var pen = NativePenPool.Get(color, width, LineJoin.Miter, out var owns);
        try
        {
            graphics.DrawEllipse(pen, x, y, ellipseWidth, ellipseHeight);
        }
        finally
        {
            if (owns)
            {
                pen.Dispose();
            }
        }
    }

    private static void FillPath(Graphics graphics, GraphicsPath path, Color? color, Brush? brush)
    {
        if (color is { } solid)
        {
            var native = NativeBrushPool.Get(solid, out var owns);
            try
            {
                graphics.FillPath(native, path);
            }
            finally
            {
                if (owns)
                {
                    native.Dispose();
                }
            }

            return;
        }

        if (brush is not null)
        {
            brush.FillPath(graphics, path);
        }
    }
}
