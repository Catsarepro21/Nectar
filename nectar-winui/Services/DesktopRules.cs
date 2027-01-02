using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services;

public static class DesktopRules
{
    public static bool Finished(string text, string phrase) =>
        !string.IsNullOrWhiteSpace(phrase) && Regex.IsMatch(text,
            @"(?<![\p{L}\p{N}])" + Regex.Escape(phrase.Trim()) + @"(?![\p{L}\p{N}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Category(string file, string? host)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is ".part" or ".crdownload" or ".download" or ".tmp" or ".partial" ||
            name.StartsWith('.') || name.StartsWith("~$")) return "";
        if (ext is ".exe" or ".msi" or ".msix") return "Installers";
        if (Regex.IsMatch(name, @"\b(invoice|receipt)\b|^(invoice|receipt)_", RegexOptions.IgnoreCase))
            return "Receipts";
        if (name.StartsWith("Screenshot", StringComparison.OrdinalIgnoreCase)) return "Screenshots";
        if (host is "figma.com" or "www.figma.com" or "www.canva.com" or "canva.com") return "Design exports";
        return ext switch
        {
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic" or ".gif" => "Images",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "Archives",
            ".mp4" or ".mov" or ".mkv" or ".webm" => "Videos",
            ".pdf" or ".docx" or ".pptx" or ".xlsx" or ".txt" or ".csv" => "Documents",
            ".mp3" or ".wav" or ".flac" => "Audio",
            ".step" or ".stl" or ".3mf" => "Models",
            _ => ""
        };
    }

    public static string PngName(string input)
    {
        var name = input.Trim();
        if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length is 0 or > 200 || name.TrimEnd(' ', '.').Length != name.Length ||
            name.Any(c => c < 32 || "<>:\u0022/\\|?*".Contains(c)) ||
            Regex.IsMatch(name, @"^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\.|$)", RegexOptions.IgnoreCase))
            throw new ArgumentException("Enter a valid filename without folders.");
        return name + ".png";
    }

    public static string Chord(string keys)
    {
        var parts = keys.Trim().ToLowerInvariant().Split('+', StringSplitOptions.TrimEntries);
        return string.Join("+", parts.Select(x => x switch
        {
            "control" => "ctrl", "windows" or "meta" => "win", "arrowleft" => "left",
            "arrowright" => "right", "arrowup" => "up", "arrowdown" => "down", _ => x
        }).OrderBy(x => x, StringComparer.Ordinal));
    }

    // Only probe Nectar's configurable Alt chords. Do not register shell shortcuts,
    // the live recovery binding or any arbitrary shortcut from an imported file.
    public static (uint Modifiers, uint Key)? ProbeChord(string chord)
    {
        var parts = Chord(chord).Split('+');
        if (!parts.Contains("alt") || parts.Distinct().Count() != parts.Length) return null;
        uint modifiers = 0, key = 0;
        foreach (var part in parts)
        {
            if (part == "alt") modifiers |= 1;
            else if (part == "ctrl") modifiers |= 2;
            else if (part == "shift") modifiers |= 4;
            else
            {
                if (key != 0) return null;
                key = part switch
                {
                    "n" => 0x4E, "p" => 0x50, "c" => 0x43, "space" => 0x20,
                    "f8" => 0x77, "f9" => 0x78, "f10" => 0x79, "left" => 0x25,
                    "right" => 0x27, "up" => 0x26, "down" => 0x28, _ => 0
                };
                if (key == 0) return null;
            }
        }
        return key == 0 ? null : (modifiers, key);
    }

    public static IEnumerable<string> Conflicts(string rows, string app, IEnumerable<string> shortcuts)
    {
        var active = shortcuts.Select(Chord).ToHashSet();
        foreach (var line in rows.Split('\n'))
        {
            var fields = line.Split(',', 3, StringSplitOptions.TrimEntries);
            if (fields.Length < 2) continue;
            if (fields[0] != "*" && !Path.GetFileNameWithoutExtension(fields[0]).Equals(app, StringComparison.OrdinalIgnoreCase)) continue;
            if (active.Contains(Chord(fields[1]))) yield return line.Trim();
        }
    }
}

// Shares the notch's pointer sample. A second monitor past the edge is not a hover.
internal sealed class ScreenEdgeIntent
{
    public enum Side { None, Volume, Brightness }
    private Side _edge;
    private long _entered;
    private bool _fired;

    public void Reset()
    {
        _edge = Side.None;
        _fired = false;
    }

    public (bool Near, Side Open) Sample(int x, int y, int left, int top, int right, int bottom,
        bool brightnessEnabled, long now)
    {
        if (x < left || x >= right || y < top || y >= bottom)
        {
            Reset();
            return (false, Side.None);
        }
        int centerOffset = Math.Abs(y - (top + (bottom - top) / 2));
        bool volumeBand = centerOffset <= 140;
        bool lightBand = brightnessEnabled && centerOffset <= Math.Max(80, (bottom - top) / 5);
        bool near = volumeBand && x < left + 80 || lightBand && x >= right - 80;
        Side side = volumeBand && x <= left + 3 ? Side.Volume
            : lightBand && x >= right - 4 ? Side.Brightness : Side.None;
        if (side != _edge)
        {
            _edge = side;
            _entered = now;
            _fired = false;
        }
        if (side == Side.None || _fired || now - _entered < (side == Side.Volume ? 90 : 120))
            return (near, Side.None);
        _fired = true;
        return (near, side);
    }
}
