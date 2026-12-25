using System.Windows.Forms;
using Easel.Visuals;
using Easel.Test.Fixtures;
using Easel.Test.Infrastructure;

namespace Easel.Test;

[STATestClass]
public sealed class XamlWindowTests
{
    [TestMethod]
    public void AWindowRootBecomesAContentForm()
    {
        using var window = new WindowView();

        Assert.IsTrue(window is Form);
        Assert.AreEqual("Window fixture", window.Title);
        Assert.AreEqual(420d, window.WidthDips);
        Assert.AreEqual(260d, window.HeightDips);
        Assert.IsNotNull(window.Content);
        Assert.AreSame(window.Content, window.Root);
        Assert.AreSame(window.Content, window.Surface.Root);
        Assert.AreEqual(AutoScaleMode.None, window.AutoScaleMode);
    }

    [TestMethod]
    public void XamlWindowSizeIsAppliedInDeviceIndependentPixels()
    {
        using var window = new WindowView();
        window.Surface.DpiScaleOverride = 1.5f;

        _ = window.Handle;

        Assert.AreEqual(630, window.Width);
        Assert.AreEqual(390, window.Height);
    }

    [TestMethod]
    public void MaximizedWindow_KeepsTheDipsSizeAsItsRestoreSize()
    {
        using var window = new WindowView();
        window.Surface.DpiScaleOverride = 1.5f;
        window.WindowState = FormWindowState.Maximized;
        try
        {
            window.Show();
            XamlTestSurface.PumpUntil(() => window.IsHandleCreated && window.WindowState == FormWindowState.Maximized);
            XamlTestSurface.Pump(80);

            window.WindowState = FormWindowState.Normal;
            XamlTestSurface.PumpUntil(() => window.WindowState == FormWindowState.Normal);
            XamlTestSurface.Pump(80);

            Assert.AreEqual(630, window.Width, "restoring a maximized window must land on the authored DIP width");
            Assert.AreEqual(390, window.Height, "restoring a maximized window must land on the authored DIP height");
        }
        finally
        {
            window.Close();
        }
    }

    [TestMethod]
    public void ACodeBehindSizeWinsOverTheXamlDips()
    {
        using var window = new WindowView();
        window.Width = 900;
        window.Surface.DpiScaleOverride = 1.5f;

        _ = window.Handle;

        Assert.AreEqual(900, window.Width);
        Assert.AreEqual(390, window.Height);
    }

    [TestMethod]
    public void WindowResourcesLandOnTheHostingSurface()
    {
        using var window = new WindowView();

        Assert.IsTrue(window.Resources.ContainsKey("Accent"));
        Assert.AreEqual(unchecked((int)0xFF0078D4), ((SolidColorBrush)window.Resources["Accent"]!).Color.ToArgb());
    }

    [TestMethod]
    public void WindowDataContextReachesTheContent()
    {
        using var window = new WindowView();
        var context = new WindowViewModel { Greeting = "Updated" };

        window.DataContext = context;

        Assert.AreSame(context, window.Surface.DataContext);
        Assert.AreSame(context, window.Content!.DataContext);
        Assert.AreEqual("Updated", window.GreetingText.Text);
    }
}
