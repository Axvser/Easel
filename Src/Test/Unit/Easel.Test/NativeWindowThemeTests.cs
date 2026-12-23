using System.Drawing;
using Easel.Visuals;

namespace Easel.Test;

/// <summary>The native window frame follows the dark palette in both activation states.</summary>
[STATestClass]
public sealed class NativeWindowThemeTests
{
    [TestMethod]
    public void DarkFrameColorsKeepTheBorderDarkWhenInactive()
    {
        var originalMode = Theme.Mode;
        try
        {
            Theme.Mode = ThemeMode.Dark;

            var active = NativeWindowTheme.FrameColors(ThemeMode.Dark, active: true);
            var inactive = NativeWindowTheme.FrameColors(ThemeMode.Dark, active: false);
            var palette = Theme.Current;

            Assert.AreEqual(ToColorRef(palette.WindowBackground), active.Border);
            Assert.AreEqual(ToColorRef(palette.WindowBackground), inactive.Border,
                "an inactive dark window must keep its dark border instead of the system white border");
            Assert.AreEqual(ToColorRef(palette.WindowBackground), inactive.Caption);
            Assert.AreEqual(ToColorRef(palette.Foreground), active.Text);
            Assert.AreEqual(ToColorRef(palette.MutedForeground), inactive.Text);
        }
        finally
        {
            Theme.Mode = originalMode;
        }
    }

    [TestMethod]
    public void LightFrameColorsStayAtTheSystemDefault()
    {
        var colors = NativeWindowTheme.FrameColors(ThemeMode.Light, active: false);

        Assert.AreEqual(unchecked((int)0xFFFFFFFF), colors.Border);
        Assert.AreEqual(unchecked((int)0xFFFFFFFF), colors.Caption);
        Assert.AreEqual(unchecked((int)0xFFFFFFFF), colors.Text);
    }

    private static int ToColorRef(Color color)
        => color.R | (color.G << 8) | (color.B << 16);
}
