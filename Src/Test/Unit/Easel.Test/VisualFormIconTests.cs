using System.Drawing;
using System.Windows.Forms;
using Easel.Test.Infrastructure;
using Easel.Visuals;

namespace Easel.Test;

/// <summary>A child window without its own icon inherits the owner's icon instead of the WinForms default.</summary>
[STATestClass]
public sealed class VisualFormIconTests
{
    [TestMethod]
    public void ChildWindowWithoutIconInheritsOwnersIcon()
    {
        using var owner = new VisualForm { StartPosition = FormStartPosition.Manual, Location = new Point(80, 80) };
        using var child = new VisualForm { Owner = owner, StartPosition = FormStartPosition.Manual, Location = new Point(160, 160) };
        owner.Icon = SystemIcons.Shield;
        owner.Show();
        child.Show();
        XamlTestSurface.Pump(80);

        Assert.AreSame(owner.Icon, child.Icon, "an unset child icon falls back to the owner's icon");
        child.Close();
        owner.Close();
    }

    [TestMethod]
    public void ExplicitChildIconWinsOverInheritance()
    {
        using var owner = new VisualForm { StartPosition = FormStartPosition.Manual, Location = new Point(80, 80) };
        using var child = new VisualForm { Owner = owner, StartPosition = FormStartPosition.Manual, Location = new Point(160, 160) };
        owner.Icon = SystemIcons.Shield;
        var explicitIcon = SystemIcons.Information;
        child.Icon = explicitIcon;
        owner.Show();
        child.Show();
        XamlTestSurface.Pump(80);

        Assert.AreSame(explicitIcon, child.Icon, "an explicitly assigned child icon is not replaced");
        child.Close();
        owner.Close();
    }
}
