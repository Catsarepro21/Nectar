using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class RadialDropTests
{
    [Theory]
    [InlineData("photo.png")]
    [InlineData("model.stl")]
    [InlineData("notes.md")]
    [InlineData("clip.mp4")]
    public void LateFileTypeKeepsDisplayedAction(string file)
    {
        var menu = RadialRingEngine.BuildSlicesForFile(null);
        for (int i = 0; i < menu.Count; i++)
        {
            double angle = i * (2 * System.Math.PI / menu.Count);
            int target = RadialRingEngine.HitTestSlice(114 * System.Math.Sin(angle),
                -114 * System.Math.Cos(angle), 66, 164, menu.Count);
            Assert.Same(menu[i], RadialRingEngine.ResolveDrop(menu, target, false, file));
        }
    }

    [Fact]
    public void DifferentConversionFamilyRequiresReselection()
    {
        var menu = RadialRingEngine.BuildConvertSubSlices("photo.png");
        Assert.Null(RadialRingEngine.ResolveDrop(menu, 0, true, "clip.mp4"));
        Assert.Same(menu[0], RadialRingEngine.ResolveDrop(menu, 0, true, "other.png"));
        Assert.Null(RadialRingEngine.ResolveDrop(menu, -1, true, "other.png"));
    }
}
