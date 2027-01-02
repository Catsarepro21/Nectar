namespace Nectar.WinUI.Services;

public static class ConvenienceRules
{
    public static bool KeepFolderTarget(string foregroundClass)
        => foregroundClass is "CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW";

    public static int Align(int edge, IEnumerable<int> targets, int radius)
        => targets.Where(t => Math.Abs(t - edge) <= radius)
            .OrderBy(t => Math.Abs(t - edge)).FirstOrDefault(edge);

    public static bool Matches(string path, string pattern, int days, DateTime modifiedUtc, DateTime nowUtc)
        => (days == 0 || modifiedUtc >= nowUtc.AddDays(-days))
            && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(path), true);

    public static (double start, double end) Slide(double start,double end,double delta,double extent)
    {
        double shift = Math.Clamp(delta, -Math.Min(start,end), Math.Max(0,extent-Math.Max(start,end)));
        return (start+shift,end+shift);
    }

    public static string Shape(IReadOnlyList<(double X,double Y)> points)
    {
        if (points.Count<5) return "ink";
        double x=points.Min(p=>p.X), y=points.Min(p=>p.Y);
        double w=points.Max(p=>p.X)-x, h=points.Max(p=>p.Y)-y;
        double length=Math.Sqrt(w*w+h*h);
        if (length<18) return "ink";
        var a=points[0]; var b=points[^1];
        if (Math.Pow(a.X-b.X,2)+Math.Pow(a.Y-b.Y,2) > .07*length*length)
        {
            // Straight shaft, then two strokes near its tip.
            int tip=Enumerable.Range(0,points.Count).MaxBy(i=>Math.Pow(points[i].X-a.X,2)+Math.Pow(points[i].Y-a.Y,2));
            if (tip<2 || tip>=points.Count-2) return "ink";
            var t=points[tip];
            double Cross((double X,double Y) p)=>(p.X-a.X)*(t.Y-a.Y)-(p.Y-a.Y)*(t.X-a.X);
            var tail=points.Skip(tip).Select(Cross).ToArray();
            if (points.Take(tip).All(p=>Math.Abs(Cross(p))<.12*length*length)
                && tail.Min()<-.04*length*length && tail.Max()>.04*length*length) return "arrow";
            return "ink";
        }
        if (w<10 || h<10) return "ink";
        var normalized=points.Select(p=>(X:Math.Abs((p.X-x)/w*2-1),Y:Math.Abs((p.Y-y)/h*2-1))).ToArray();
        double circle=normalized.Average(p=>Math.Abs(Math.Sqrt(p.X*p.X+p.Y*p.Y)-1));
        double box=normalized.Average(p=>1-Math.Max(p.X,p.Y));
        return Math.Min(circle,box)>.17?"ink":circle<=box?"ellipse":"box";
    }
}

public static class EverydayRules
{
    public static readonly string[] GestureKeys=["explorer","draw","magnet","repeat","save","peek","folders","movebehind","locate","levels","spring"];
    public static string GestureTitle(int id)=>id switch
    {
        0=>"Explorer · Show more options → Nectar file actions",
        1=>"Hold Ctrl + Alt + F8 to zoom and draw arrows",
        2=>"Magnetic window edges",
        3=>"Ctrl + Alt + F9 to repeat the last snip",
        4=>"Drop folders beside supported Save As dialogs",
        5=>"Quick Look · Space in Explorer, then ← or → to browse",
        6=>"Remember closed Explorer folders for this session",
        7=>"Hold Ctrl + Alt + F10 to move a background window",
        8=>"Shake the mouse to highlight the pointer",
        9=>"Remember app volume · switching off clears saved levels",
        10=>"Drag files over running Dock icons to choose a window",
        _=>throw new ArgumentOutOfRangeException(nameof(id))
    };
    public static int GestureId(string key)=>Array.IndexOf(GestureKeys,key);

    public static bool MatchesGesture(int id, string[] terms)
    {
        if (terms.Length == 0) return false;
        string aliases = id switch
        {
            0 => "context menu right click",
            1 => "annotate screen",
            2 => "snap align windows",
            3 => "screenshot capture",
            4 => "save dialog",
            5 => "preview files quicklook spacebar",
            6 => "reopen folder history",
            7 => "move behind",
            8 => "find cursor locator",
            9 => "audio mixer memory",
            10 => "drag drop spring",
            _ => ""
        };
        string keywords = $"shortcuts gestures {GestureTitle(id)} {aliases}";
        return terms.All(term => keywords.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
    public static byte Tint(byte basis,byte sample)=>(byte)Math.Min(74,(basis*85+sample*15)/100);
    public static int NameLength(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot > 0 && dot < name.Length-1 ? dot : name.Length;
    }

    public static bool CanRestore(string current, string original, long size, DateTime modified)
    {
        var f = new FileInfo(current);
        return f.Exists && !File.Exists(original) && !Directory.Exists(original) &&
            f.Length == size && f.LastWriteTimeUtc == modified &&
            (f.Attributes & FileAttributes.ReparsePoint)==0 &&
            new DirectoryInfo(Path.GetDirectoryName(original)!) is { Exists:true } dir &&
            !dir.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    public static bool CanPreviewText(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".txt" or ".md" or ".json" or ".csv" or ".cs" or ".py" or ".js" or ".xml" or ".log" or ".yaml" or ".yml";

    public static string[] Neighbors(IEnumerable<string> paths, string selected)
    {
        var files = paths.Take(500).Append(selected).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p=>p,StringComparer.OrdinalIgnoreCase).ToArray();
        return files;
    }
}

public sealed class ChangeHistory
{
    private readonly List<(string Label,Func<bool> Restore)> stack = [];
    public string? Latest => stack.Count==0 ? null : stack[^1].Label;
    public void Add(string label, Func<bool> restore)
    {
        if(stack.Count>=20) stack.RemoveAt(0);
        stack.Add((label,restore));
    }
    public bool Undo()
    {
        if(stack.Count==0) return false;
        var last=stack[^1];
        stack.RemoveAt(stack.Count-1);
        try { return last.Restore(); } catch { return false; }
    }
    public static ChangeHistory Session {get;} = new();
}
