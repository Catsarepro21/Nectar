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
