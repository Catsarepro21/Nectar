using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;
public class EverydayTests
{
    [Theory]
    [InlineData("quicklook", "peek")]
    [InlineData("PREVIEW explorer", "peek")]
    [InlineData("snap windows", "magnet")]
    [InlineData("find cursor", "locate")]
    [InlineData("mixer volume", "levels")]
    [InlineData("drag dock", "spring")]
    [InlineData("F9 screenshot", "repeat")]
    public void GestureSearchTargetsOneSwitch(string query, string key)
    {
        var matches = EverydayRules.GestureKeys.Where(k =>
            EverydayRules.MatchesGesture(EverydayRules.GestureId(k), query.Split(' ')));
        Assert.Equal(key, Assert.Single(matches));
    }

    [Fact]
    public void GestureResultsStayHiddenForEmptyOrUnrelatedSearch()
    {
        foreach (string key in EverydayRules.GestureKeys)
        {
            int id = EverydayRules.GestureId(key);
            Assert.False(EverydayRules.MatchesGesture(id, []));
            Assert.False(EverydayRules.MatchesGesture(id, ["quick", "mixer"]));
        }
    }

    [Theory]
    [InlineData(".env",4)]
    [InlineData("image.png",5)]
    [InlineData("a.tar.gz",5)]
    [InlineData("LICENSE",7)]
    public void RenameSelectsStem(string name,int count) => Assert.Equal(count,EverydayRules.NameLength(name));

    [Fact]
    public void PreviewIncludesOriginalAndBoundsEnumeration()
    {
        var set=EverydayRules.Neighbors(Enumerable.Range(0,900).Select(i=>i+".txt"),"end.txt");
        Assert.Equal(501,set.Length);
        Assert.Contains("end.txt",set);
        Assert.False(EverydayRules.CanPreviewText("a.txt.exe"));
    }

    [Theory]
    [InlineData("explorer",0)]
    [InlineData("peek",5)]
    [InlineData("spring",10)]
    [InlineData("folders",6)]
    [InlineData("unknown",-1)]
    public void LinkTargetsSpecificControl(string key,int id)=>Assert.Equal(id,EverydayRules.GestureId(key));

    [Fact]
    public void EveryGestureHasOneSearchKeyAndTitle()
    {
        var keys=EverydayRules.GestureKeys;
        Assert.Equal(11,keys.Distinct().Count());
        for(int i=0;i<keys.Length;i++)
        {
            Assert.Equal(i,EverydayRules.GestureId(keys[i]));
            Assert.NotEmpty(EverydayRules.GestureTitle(i));
        }
    }

    [Fact]
    public void WallpaperHighlightsStayDarkEnoughForWhiteControls()
    {
        Assert.Equal(74,(int)EverydayRules.Tint(255,255));
        Assert.True(EverydayRules.Tint(12,255)>EverydayRules.Tint(12,0));
    }

    [Fact]
    public void HistoryIsBoundedAndSkipsStaleChanges()
    {
        var history=new ChangeHistory();
        for(int i=0;i<22;i++)history.Add(i.ToString(),()=>true);
        history.Add("gone",()=>false);
        Assert.False(history.Undo());
        Assert.Equal("21",history.Latest);
        for(int i=0;i<19;i++)Assert.True(history.Undo());
        Assert.Null(history.Latest);
    }

    [Fact]
    public void UndoNeverReplacesNewFileOrChangedContent()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var path=Path.Combine(dir.FullName,"current.txt");
            var previous=Path.Combine(dir.FullName,"old.txt");
            File.WriteAllText(path,"a");
            var stamp=File.GetLastWriteTimeUtc(path);
            Assert.True(EverydayRules.CanRestore(path,previous,1,stamp));
            File.WriteAllText(previous,"b");
            Assert.False(EverydayRules.CanRestore(path,previous,1,stamp));
            File.Delete(previous);
            File.AppendAllText(path,"b");
            Assert.False(EverydayRules.CanRestore(path,previous,1,stamp));
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public void ShakeSuppressionAndReenableAreIndependent()
    {
        using var service=new GlobalMouseShakeService();
        service.IsEnabled=false;
        service.Locate=true;
        service.SetSuppressed(true);
        service.SetSuppressed(false);
        Assert.True(service.Locate);
        Assert.False(service.IsEnabled);
        service.Locate=false;
        service.IsEnabled=true;
        Assert.False(service.Locate);
    }

    [Fact]
    public void PointerHighlightHasCooldownAndDragResetsHistory()
    {
        var detector=new ShakeShelfEngine(3,540,36,1600);
        int count=0;
        for(int i=0;i<12;i++)
            if(detector.RecordSample(i%2*70,0,i*45,true))count++;
        Assert.Equal(1,count);
        detector.Reset();
        Assert.False(detector.RecordSample(100,0,3000,true));
    }

    [Fact]
    public void AStaleUndoDoesNotBlockEarlierActions()
    {
        var history=new ChangeHistory();
        bool restored=false;
        history.Add("valid",()=>restored=true);
        history.Add("missing",()=>throw new IOException());
        Assert.False(history.Undo());
        Assert.True(history.Undo());
        Assert.True(restored);
    }
}
