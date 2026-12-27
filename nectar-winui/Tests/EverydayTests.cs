using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;
public class EverydayTests
{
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
}
