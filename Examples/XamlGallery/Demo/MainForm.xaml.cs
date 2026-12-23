using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Easel;
using Easel.Visuals;

namespace Gallery;

/// <summary>The gallery window; the session and its shell are declared in XAML.</summary>
public sealed partial class MainForm : Window
{
    public MainForm()
    {
        InitializeComponent();
        Icon = CreateAppIcon();
    }

    /// <summary>The composition root the XAML declared as this window's data context.</summary>
    internal GallerySession Session => (GallerySession?)DataContext
        ?? throw new InvalidOperationException("The window was built without a gallery session.");

    // 与 VisualTitleBar.Icon 的蓝色圆角方块同形；原生窗口图标和继承它的子窗口共用这一份。
    private static Icon CreateAppIcon()
    {
        using var bitmap = new Bitmap(32, 32, PixelFormat.Format32bppPArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var path = new GraphicsPath();
            path.AddArc(0, 0, 10, 10, 180, 90);
            path.AddArc(22, 0, 10, 10, 270, 90);
            path.AddArc(22, 22, 10, 10, 0, 90);
            path.AddArc(0, 22, 10, 10, 90, 90);
            path.CloseFigure();
            using var brush = new SolidBrush(Theme.Current.Accent);
            graphics.FillPath(brush, path);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
