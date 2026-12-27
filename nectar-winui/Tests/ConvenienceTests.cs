using Nectar.WinUI.Services;
using Xunit;
namespace Nectar.WinUI.Tests;
public class ConvenienceTests
{
    [Theory]
    [InlineData("CabinetWClass",true)]
    [InlineData("WorkerW",true)]
    [InlineData("UnrelatedWindow",false)]
    [InlineData("#32770",false)]
    public void KeepTargetForExplorerButReevaluateNewDialogs(string foreground, bool expected)
        => Assert.Equal(expected,ConvenienceRules.KeepFolderTarget(foreground));

    [Fact] public void ReleaseBeyondSnapRadius()
    {
        Assert.Equal(120,ConvenienceRules.Align(117,[124,120],8));
        Assert.Equal(111,ConvenienceRules.Align(111,[120],8));
    }
    [Fact] public void ReverseDragClamps()
    {
        Assert.Equal((30d,0d),ConvenienceRules.Slide(50,20,-40,100));
        Assert.Equal((70d,100d),ConvenienceRules.Slide(20,50,90,100));
    }
    [Fact] public void SearchUsesRollingDate()
    {
        var now=System.DateTime.UtcNow;
        Assert.True(ConvenienceRules.Matches("a.PDF","*.pdf",7,now.AddDays(-7),now));
        Assert.False(ConvenienceRules.Matches("a.pdf","*.pdf",7,now.AddDays(-8),now));
        Assert.False(ConvenienceRules.Matches("a.pdf.zip","*.pdf",0,now,now));
    }
    [Fact] public void Shapes()
    {
        Assert.Equal("box",ConvenienceRules.Shape([(0,0),(40,0),(40,40),(0,40),(0,0)]));
        Assert.Equal("ellipse",ConvenienceRules.Shape([(0,20),(20,0),(40,20),(20,40),(0,20)]));
        Assert.Equal("ellipse",ConvenienceRules.Shape([(0,20),(6,6),(20,0),(34,6),(40,20),(34,34),(20,40),(6,34),(0,20)]));
        Assert.Equal("arrow",ConvenienceRules.Shape([(0,0),(40,0),(100,0),(80,-12),(100,0),(80,12)]));
        Assert.Equal("ink",ConvenienceRules.Shape([(0,0),(3,2)]));
    }
}
