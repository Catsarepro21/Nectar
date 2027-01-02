using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public enum RadialFileCategory
{
    Image = 0,
    Video = 1,
    Document = 2,
    Model3D = 3,
    Generic = 4
}

public sealed record RadialSliceSpec(
    string ActionId,
    string Label,
    string Subtitle,
    string IconGlyph,
    bool IsDestructive = false);

public sealed record RadialActionOutcome(
    bool Success,
    string Title,
    string Detail,
    string? OutputPath = null);

public sealed record StlBoundingBox(
    double WidthMm,
    double DepthMm,
    double HeightMm,
    int TriangleCount);

public sealed record EphemeralShelfMetadata(
    string OriginalFileName,
    string StagedFileName,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ExpiresUtc);

/// <summary>
/// Detects a deliberate horizontal mid-drag shake (3+ rapid direction reversals above a DPI-scaled threshold)
/// without false-triggering on normal linear drags or micro-jitter.
/// </summary>
public sealed class DragShakeDetector
{
    private readonly double _minSwingDip;
    private readonly long _windowMs;
    private readonly long _cooldownMs;
    private readonly int _requiredReversals;

    private bool _hasAnchor;
    private double _anchorX;
    private int _lastDirection; // -1 left, +1 right, 0 none
    private readonly Queue<long> _reversalTimestamps = new();
    private long _lastTriggerMs = long.MinValue;

    public DragShakeDetector(
        double minSwingDip = 36.0,
        long windowMs = 480,
        long cooldownMs = 900,
        int requiredReversals = 3)
    {
        _minSwingDip = Math.Max(12.0, minSwingDip);
        _windowMs = Math.Max(150, windowMs);
        _cooldownMs = Math.Max(200, cooldownMs);
        _requiredReversals = Math.Max(2, requiredReversals);
    }

    public void Reset()
    {
        _hasAnchor = false;
        _anchorX = 0;
        _lastDirection = 0;
        _reversalTimestamps.Clear();
    }

    public bool AddSample(double xPx, double yPx, long timestampMs, double dpiScale = 1.0)
    {
        _ = yPx;
        double thresholdPx = _minSwingDip * Math.Clamp(dpiScale, 0.75, 4.0);

        if (!_hasAnchor)
        {
            _hasAnchor = true;
            _anchorX = xPx;
            _lastDirection = 0;
            return false;
        }

        double delta = xPx - _anchorX;
        if (Math.Abs(delta) < thresholdPx)
        {
            return false;
        }

        int direction = delta > 0 ? 1 : -1;
        _anchorX = xPx;

        if (_lastDirection != 0 && direction != _lastDirection)
        {
            _reversalTimestamps.Enqueue(timestampMs);
            while (_reversalTimestamps.Count > 0 && (timestampMs - _reversalTimestamps.Peek()) > _windowMs)
            {
                _reversalTimestamps.Dequeue();
            }

            if (_reversalTimestamps.Count >= _requiredReversals &&
                (_lastTriggerMs == long.MinValue || (timestampMs - _lastTriggerMs) >= _cooldownMs))
            {
                _lastTriggerMs = timestampMs;
                _reversalTimestamps.Clear();
                _lastDirection = direction;
                return true;
            }
        }

        _lastDirection = direction;
        return false;
    }
}

/// <summary>
/// Pure-C# geometry, context routing, format conversion, and non-destructive local file actions
/// for Nectar's Radial Quick-Action Ring.
/// </summary>
public static class RadialRingEngine
{
    public const int DefaultSliceCount = 6;
    public const long DragReleaseGraceMs = 180;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".avif", ".gif"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v"
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".doc", ".md", ".txt", ".xlsx", ".pptx", ".csv", ".json", ".rtf", ".html"
    };

    private static readonly HashSet<string> Model3DExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".stl", ".obj", ".3mf", ".step", ".stp", ".blend", ".fbx", ".glb", ".gltf"
    };

    private static readonly HashSet<string> PngMetadataChunks = new(StringComparer.Ordinal)
    {
        "eXIf", "tEXt", "iTXt", "zTXt", "tIME"
    };

    public static RadialFileCategory ClassifyFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return RadialFileCategory.Generic;
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return RadialFileCategory.Generic;
        if (ImageExtensions.Contains(ext)) return RadialFileCategory.Image;
        if (VideoExtensions.Contains(ext)) return RadialFileCategory.Video;
        if (DocumentExtensions.Contains(ext)) return RadialFileCategory.Document;
        if (Model3DExtensions.Contains(ext)) return RadialFileCategory.Model3D;
        return RadialFileCategory.Generic;
    }

    public static IReadOnlyList<RadialSliceSpec> BuildSlicesForFile(string? path)
    {
        return ClassifyFile(path) switch
        {
            RadialFileCategory.Image =>
            [
                new("share", "Share", "Windows Share", "\uE72D"),
                new("convert_menu", "Convert", "PNG, JPG, WebP, ICO, Resize", "\uE8AB"),
                new("strip_exif", "Clean photo", "Copy without metadata", "\uE72E"),
                new("compress", "Create ZIP", "Compress a copy", "\uF012"),
                new("stage_drop", "Drop Tray", "Stage in Notch Drop", "\uE896"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8")
            ],
            RadialFileCategory.Video =>
            [
                new("share", "Share", "Windows Share", "\uE72D"),
                new("convert_menu", "Convert", "MP4, <10MB, GIF, MP3", "\uE8AB"),
                new("compress", "Create ZIP", "Compress a copy", "\uF012"),
                new("stage_drop", "Drop Tray", "Stage in Notch Drop", "\uE896"),
                new("open_folder", "Open Folder", "Reveal in Explorer", "\uE8B7"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8")
            ],
            RadialFileCategory.Document =>
            [
                new("share", "Share", "Windows Share", "\uE72D"),
                new("convert_menu", "Convert", "HTML, JSON, CSV, Base64", "\uE8AB"),
                new("notion_drop", "Notion", "Send to Notion", "\uE70F"),
                new("compress", "Create ZIP", "Compress a copy", "\uF012"),
                new("stage_drop", "Drop Tray", "Stage in Notch Drop", "\uE896"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8")
            ],
            RadialFileCategory.Model3D =>
            [
                new("share", "Share", "Windows Share", "\uE72D"),
                new("convert_menu", "Convert", "Binary / ASCII STL", "\uE8AB"),
                new("inspect_3d", "Inspect Size", "Read STL bounds (mm)", "\uE809"),
                new("compress", "Create ZIP", "Compress a copy", "\uF012"),
                new("stage_drop", "Drop Tray", "Stage in Notch Drop", "\uE896"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8")
            ],
            _ =>
            [
                new("share", "Share", "Windows Share", "\uE72D"),
                new("convert_menu", "Convert", "Base64, SHA-256, Zip", "\uE8AB"),
                new("compress", "Create ZIP", "Compress a copy", "\uF012"),
                new("stage_drop", "Drop Tray", "Stage in Notch Drop", "\uE896"),
                new("open_folder", "Open Folder", "Reveal in Explorer", "\uE8B7"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8")
            ]
        };
    }

    /// <summary>
    /// Builds the 6-slice in-place Convert &amp; Utility sub-ring tailored to the staged/dropped file.
    /// </summary>
    public static IReadOnlyList<RadialSliceSpec> BuildConvertSubSlices(string? path)
    {
        return ClassifyFile(path) switch
        {
            RadialFileCategory.Image =>
            [
                new("conv_png", "To PNG", "Lossless PNG copy", "\uEB9F"),
                new("conv_jpg", "To JPG", "Compact JPEG (90%)", "\uEB9F"),
                new("conv_webp", "To WebP", "Modern web image", "\uEB9F"),
                new("conv_ico", "To ICO", "Windows icon (.ico)", "\uE7C3"),
                new("conv_resize50", "Resize 50%", "Half-resolution copy", "\uE740"),
                new("convert_back", "Back", "Return to main ring", "\uE72B")
            ],
            RadialFileCategory.Video =>
            [
                new("conv_mp4", "To MP4", "H.264 compatible MP4", "\uE714"),
                new("conv_fit10mb", "Fit <10 MB", "Discord-ready shrink", "\uE73F"),
                new("conv_gif", "To GIF", "12fps loopable GIF", "\uF4A9"),
                new("conv_mp3", "To MP3", "Extract audio track", "\uE8D6"),
                new("media_encoder", "Play video", "Open in default app", "\uE768"),
                new("convert_back", "Back", "Return to main ring", "\uE72B")
            ],
            RadialFileCategory.Document =>
            [
                new("conv_md_html", "MD → HTML", "Styled obsidian HTML", "\uE943"),
                new("conv_csv_json", "CSV ↔ JSON", "Structured data swap", "\uE8AB"),
                new("conv_pretty_json", "Pretty JSON", "Format & indent JSON", "\uE943"),
                new("conv_base64", "To Base64", "Save Base64 text", "\uE8C1"),
                new("conv_sha256", "SHA-256", "Copy file checksum", "\uE72E"),
                new("convert_back", "Back", "Return to main ring", "\uE72B")
            ],
            RadialFileCategory.Model3D =>
            [
                new("conv_stl_bin", "Binary STL", "Compact binary mesh", "\uE809"),
                new("conv_stl_ascii", "ASCII STL", "Readable text mesh", "\uE809"),
                new("inspect_3d", "Inspect Size", "Read STL bounds (mm)", "\uE9D9"),
                new("conv_sha256", "SHA-256", "Copy file checksum", "\uE72E"),
                new("compress", "Create ZIP", "Compress a copy", "\uF012"),
                new("convert_back", "Back", "Return to main ring", "\uE72B")
            ],
            _ =>
            [
                new("conv_base64", "To Base64", "Save Base64 text", "\uE8C1"),
                new("conv_sha256", "SHA-256", "Copy file checksum", "\uE72E"),
                new("compress", "Create ZIP", "Compress a copy", "\uF012"),
                new("stage_drop", "Drop Tray", "Stage in Notch Drop", "\uE896"),
                new("open_folder", "Open Folder", "Reveal in Explorer", "\uE8B7"),
                new("convert_back", "Back", "Return to main ring", "\uE72B")
            ]
        };
    }

    // Explorer may reveal the filename only after release. Never reinterpret a
    // displayed sector as the same index in a different file type's menu.
    public static bool ShouldHideAfterDragRelease(
        bool openedForDrag,
        bool leftButtonDown,
        long shownAtTickMs,
        long releaseAtTickMs,
        long nowTickMs)
    {
        if (!openedForDrag || leftButtonDown) return false;
        if (nowTickMs - shownAtTickMs <= DragReleaseGraceMs) return false;
        if (releaseAtTickMs == 0) return false;
        return nowTickMs - releaseAtTickMs >= DragReleaseGraceMs;
    }

    public static (bool Allowed, string Title, string Detail) ValidateDrop(string actionId, int itemCount, bool hasFolder)
    {
        if (itemCount <= 0)
            return (false, "Choose files", "No valid files were dropped.");

        if (hasFolder && actionId != "compress")
            return (false, "Choose files", "Folders can be dropped on Create ZIP.");

        if (itemCount > 1 && actionId is not ("share" or "copy_path" or "compress" or "stage_drop"))
            return (false, "Choose one file", "Share, Copy Path, Create ZIP, and Drop Tray accept multiple files.");

        return (true, string.Empty, string.Empty);
    }

    public static RadialSliceSpec? ResolveDrop(
        IReadOnlyList<RadialSliceSpec> displayed, int index, bool converting, string path)
    {
        if (index < 0 || index >= displayed.Count) return null;
        var choice = displayed[index];
        if (!converting || choice.ActionId == "convert_back") return choice;
        return BuildConvertSubSlices(path).Any(x => x.ActionId == choice.ActionId) ? choice : null;
    }

    public static int HitTestSlice(
        double dx,
        double dy,
        double innerRadius,
        double outerRadius,
        int sliceCount = DefaultSliceCount)
    {
        if (sliceCount <= 0 || outerRadius <= innerRadius) return -1;
        double radius = Math.Sqrt(dx * dx + dy * dy);
        if (radius < innerRadius || radius > outerRadius) return -1;

        double stepDeg = 360.0 / sliceCount;
        double angleDeg = (Math.Atan2(dy, dx) * 180.0 / Math.PI) + 90.0 + (stepDeg * 0.5);
        angleDeg = ((angleDeg % 360.0) + 360.0) % 360.0;
        int index = (int)Math.Floor(angleDeg / stepDeg);
        return Math.Clamp(index, 0, sliceCount - 1);
    }

    public static (double Left, double Top) ClampRingOrigin(
        double cursorX,
        double cursorY,
        double ringDiameter,
        double workLeft,
        double workTop,
        double workRight,
        double workBottom,
        double margin = 12.0)
    {
        double half = ringDiameter * 0.5;
        double minLeft = workLeft + margin;
        double maxLeft = Math.Max(minLeft, workRight - ringDiameter - margin);
        double minTop = workTop + margin;
        double maxTop = Math.Max(minTop, workBottom - ringDiameter - margin);

        double left = Math.Clamp(cursorX - half, minLeft, maxLeft);
        double top = Math.Clamp(cursorY - half, minTop, maxTop);
        return (left, top);
    }

    public static string TruncateDisplayFilename(string? path, int maxChars = 18)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Drop a file";
        string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = path;
        if (name.Length <= maxChars) return name;

        string ext = Path.GetExtension(name);
        if (ext.Length > 0 && ext.Length < maxChars - 4)
        {
            int stemBudget = Math.Max(4, maxChars - ext.Length - 1);
            return $"{name[..stemBudget]}…{ext}";
        }

        return $"{name[..(maxChars - 1)]}…";
    }

    /// <summary>
    /// Wraps PNG bytes inside a standard Windows Vista+ .ico container (ICONDIR + ICONDIRENTRY + PNG payload).
    /// </summary>
    public static byte[] PackPngAsIco(byte[] pngBytes, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        byte[] ico = new byte[22 + pngBytes.Length];
        // ICONDIR (6 bytes): Reserved=0, Type=1 (icon), Count=1
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4, 2), 1);
        // ICONDIRENTRY (16 bytes)
        ico[6] = width is >= 1 and < 256 ? (byte)width : (byte)0;
        ico[7] = height is >= 1 and < 256 ? (byte)height : (byte)0;
        ico[8] = 0; // Color count
        ico[9] = 0; // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(10, 2), 1);  // Color planes
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(12, 2), 32); // Bits per pixel
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(14, 4), (uint)pngBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(18, 4), 22u); // Image offset
        Buffer.BlockCopy(pngBytes, 0, ico, 22, pngBytes.Length);
        return ico;
    }

    /// <summary>
    /// Computes target video bitrate (kbps) to fit a clip under a target size (e.g., 9.5 MB for Discord's 10 MB limit).
    /// </summary>
    public static int ComputeTargetVideoBitrateKbps(double durationSeconds, double targetMegabytes = 9.5, int audioKbps = 96)
    {
        double safeSeconds = Math.Max(1.0, durationSeconds);
        double totalKbps = (targetMegabytes * 8192.0) / safeSeconds;
        int videoKbps = (int)Math.Floor(totalKbps - Math.Max(32, audioKbps));
        return Math.Clamp(videoKbps, 180, 12000);
    }

    public static RadialActionOutcome ConvertMarkdownToHtml(string sourcePath, string? outputPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new RadialActionOutcome(false, "MD → HTML", "Source file not found.");

        try
        {
            string md = File.ReadAllText(sourcePath, Encoding.UTF8);
            string title = Path.GetFileNameWithoutExtension(sourcePath);
            string target = outputPath ?? BuildNonDestructivePath(sourcePath, string.Empty, ".html");

            var body = new StringBuilder();
            bool inCode = false;
            bool inList = false;

            foreach (string rawLine in md.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    if (inList) { body.AppendLine("</ul>"); inList = false; }
                    body.AppendLine(inCode ? "</code></pre>" : "<pre><code>");
                    inCode = !inCode;
                    continue;
                }
                if (inCode)
                {
                    body.AppendLine(System.Net.WebUtility.HtmlEncode(rawLine));
                    continue;
                }
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    if (inList) { body.AppendLine("</ul>"); inList = false; }
                    continue;
                }
                if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
                {
                    if (!inList) { body.AppendLine("<ul>"); inList = true; }
                    body.Append("<li>").Append(System.Net.WebUtility.HtmlEncode(trimmed[2..])).AppendLine("</li>");
                    continue;
                }
                if (inList) { body.AppendLine("</ul>"); inList = false; }

                if (trimmed.StartsWith("### ", StringComparison.Ordinal))
                    body.Append("<h3>").Append(System.Net.WebUtility.HtmlEncode(trimmed[4..])).AppendLine("</h3>");
                else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
                    body.Append("<h2>").Append(System.Net.WebUtility.HtmlEncode(trimmed[3..])).AppendLine("</h2>");
                else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
                    body.Append("<h1>").Append(System.Net.WebUtility.HtmlEncode(trimmed[2..])).AppendLine("</h1>");
                else
                    body.Append("<p>").Append(System.Net.WebUtility.HtmlEncode(trimmed)).AppendLine("</p>");
            }
            if (inList) body.AppendLine("</ul>");
            if (inCode) body.AppendLine("</code></pre>");

            string html = $$"""
                <!DOCTYPE html>
                <html lang="en">
                <head>
                <meta charset="utf-8" />
                <title>{{System.Net.WebUtility.HtmlEncode(title)}}</title>
                <style>
                body { background:#0b0d12; color:#e6ecf5; font-family:'Segoe UI Variable',system-ui,sans-serif; max-width:780px; margin:48px auto; padding:0 24px; line-height:1.65; }
                h1,h2,h3 { color:#ffffff; font-weight:600; }
                pre { background:#141821; border:1px solid rgba(255,255,255,0.12); border-radius:10px; padding:14px; overflow-x:auto; }
                code { font-family:'Cascadia Mono',Consolas,monospace; font-size:0.9em; }
                </style>
                </head>
                <body>
                {{body}}
                </body>
                </html>
                """;
            File.WriteAllText(target, html, Encoding.UTF8);
            return new RadialActionOutcome(true, "Converted to HTML", $"Saved {Path.GetFileName(target)}", target);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "MD → HTML", ex.Message);
        }
    }

    public static RadialActionOutcome ConvertCsvOrJson(string sourcePath, string? outputPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new RadialActionOutcome(false, "CSV ↔ JSON", "Source file not found.");

        string ext = Path.GetExtension(sourcePath);
        if (ext.Equals(".csv", StringComparison.OrdinalIgnoreCase))
            return ConvertCsvToJson(sourcePath, outputPath);
        if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            return ConvertJsonToCsv(sourcePath, outputPath);

        return new RadialActionOutcome(false, "CSV ↔ JSON", $"Expected .csv or .json (got {ext}).");
    }

    public static RadialActionOutcome ConvertCsvToJson(string sourcePath, string? outputPath = null)
    {
        try
        {
            string[] lines = File.ReadAllLines(sourcePath, Encoding.UTF8)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .ToArray();
            if (lines.Length == 0)
                return new RadialActionOutcome(false, "CSV → JSON", "CSV file is empty.");

            var headers = ParseCsvLine(lines[0]);
            var rows = new List<Dictionary<string, string>>();
            for (int i = 1; i < lines.Length; i++)
            {
                var cols = ParseCsvLine(lines[i]);
                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int c = 0; c < headers.Count; c++)
                {
                    string key = string.IsNullOrWhiteSpace(headers[c]) ? $"col_{c + 1}" : headers[c];
                    row[key] = c < cols.Count ? cols[c] : string.Empty;
                }
                rows.Add(row);
            }

            string target = outputPath ?? BuildNonDestructivePath(sourcePath, string.Empty, ".json");
            string json = JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(target, json, Encoding.UTF8);
            return new RadialActionOutcome(true, "CSV → JSON", $"Saved {Path.GetFileName(target)} ({rows.Count} rows).", target);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "CSV → JSON", ex.Message);
        }
    }

    public static RadialActionOutcome ConvertJsonToCsv(string sourcePath, string? outputPath = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(sourcePath, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return new RadialActionOutcome(false, "JSON → CSV", "JSON root must be an array of objects.");

            var headers = new List<string>();
            var headerSet = new HashSet<string>(StringComparer.Ordinal);
            var objects = new List<JsonElement>();

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                objects.Add(el);
                foreach (var prop in el.EnumerateObject())
                {
                    if (headerSet.Add(prop.Name)) headers.Add(prop.Name);
                }
            }

            if (headers.Count == 0)
                return new RadialActionOutcome(false, "JSON → CSV", "No object rows found in JSON array.");

            var sb = new StringBuilder();
            sb.AppendLine(string.Join(",", headers.Select(EscapeCsvField)));
            foreach (var obj in objects)
            {
                var fields = new List<string>(headers.Count);
                foreach (string h in headers)
                {
                    string val = obj.TryGetProperty(h, out var prop)
                        ? prop.ValueKind == JsonValueKind.String ? (prop.GetString() ?? string.Empty) : prop.ToString()
                        : string.Empty;
                    fields.Add(EscapeCsvField(val));
                }
                sb.AppendLine(string.Join(",", fields));
            }

            string target = outputPath ?? BuildNonDestructivePath(sourcePath, string.Empty, ".csv");
            File.WriteAllText(target, sb.ToString(), Encoding.UTF8);
            return new RadialActionOutcome(true, "JSON → CSV", $"Saved {Path.GetFileName(target)} ({objects.Count} rows).", target);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "JSON → CSV", ex.Message);
        }
    }

    public static RadialActionOutcome PrettyPrintJson(string sourcePath, string? outputPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new RadialActionOutcome(false, "Pretty JSON", "Source file not found.");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(sourcePath, Encoding.UTF8));
            string target = outputPath ?? BuildNonDestructivePath(sourcePath, "_pretty", ".json");
            string pretty = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(target, pretty, Encoding.UTF8);
            return new RadialActionOutcome(true, "Pretty JSON", $"Saved {Path.GetFileName(target)}.", target);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "Pretty JSON", ex.Message);
        }
    }

    public static RadialActionOutcome EncodeFileToBase64(string sourcePath, string? outputPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new RadialActionOutcome(false, "To Base64", "Source file not found.");
        try
        {
            string b64 = Convert.ToBase64String(File.ReadAllBytes(sourcePath));
            string target = outputPath ?? BuildNonDestructivePath(sourcePath, ".b64", ".txt");
            File.WriteAllText(target, b64, Encoding.ASCII);
            return new RadialActionOutcome(true, "Base64 Saved", $"Saved {Path.GetFileName(target)} ({FormatBytes(b64.Length)}).", target);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "To Base64", ex.Message);
        }
    }

    public static RadialActionOutcome ComputeSha256Hex(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new RadialActionOutcome(false, "SHA-256", "Source file not found.");
        try
        {
            using var stream = File.OpenRead(sourcePath);
            byte[] hash = SHA256.HashData(stream);
            string hex = Convert.ToHexString(hash).ToLowerInvariant();
            return new RadialActionOutcome(true, "SHA-256 Copied", hex);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "SHA-256", ex.Message);
        }
    }

    /// <summary>
    /// Converts a .stl mesh non-destructively between Binary STL and ASCII STL.
    /// </summary>
    public static RadialActionOutcome ConvertStlFormat(string sourcePath, bool toBinary, string? outputPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new RadialActionOutcome(false, "Convert STL", "STL file not found.");

        try
        {
            var triangles = ReadStlTriangles(File.ReadAllBytes(sourcePath));
            if (triangles.Count == 0)
                return new RadialActionOutcome(false, "Convert STL", "Could not parse STL triangles.");

            string suffix = toBinary ? "_binary" : "_ascii";
            string target = outputPath ?? BuildNonDestructivePath(sourcePath, suffix, ".stl");

            if (toBinary)
            {
                byte[] buf = new byte[84 + triangles.Count * 50];
                Encoding.ASCII.GetBytes("Nectar Binary STL").CopyTo(buf, 0);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(80, 4), (uint)triangles.Count);
                int off = 84;
                foreach (var t in triangles)
                {
                    WriteVec3(buf.AsSpan(off, 12), t.Nx, t.Ny, t.Nz);
                    WriteVec3(buf.AsSpan(off + 12, 12), t.X1, t.Y1, t.Z1);
                    WriteVec3(buf.AsSpan(off + 24, 12), t.X2, t.Y2, t.Z2);
                    WriteVec3(buf.AsSpan(off + 36, 12), t.X3, t.Y3, t.Z3);
                    off += 50;
                }
                File.WriteAllBytes(target, buf);
                return new RadialActionOutcome(true, "Binary STL Saved", $"{Path.GetFileName(target)} ({triangles.Count:N0} tris).", target);
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine("solid nectar_export");
                foreach (var t in triangles)
                {
                    sb.AppendLine(FormattableString.Invariant($"  facet normal {t.Nx} {t.Ny} {t.Nz}"));
                    sb.AppendLine("    outer loop");
                    sb.AppendLine(FormattableString.Invariant($"      vertex {t.X1} {t.Y1} {t.Z1}"));
                    sb.AppendLine(FormattableString.Invariant($"      vertex {t.X2} {t.Y2} {t.Z2}"));
                    sb.AppendLine(FormattableString.Invariant($"      vertex {t.X3} {t.Y3} {t.Z3}"));
                    sb.AppendLine("    endloop");
                    sb.AppendLine("  endfacet");
                }
                sb.AppendLine("endsolid nectar_export");
                File.WriteAllText(target, sb.ToString(), Encoding.ASCII);
                return new RadialActionOutcome(true, "ASCII STL Saved", $"{Path.GetFileName(target)} ({triangles.Count:N0} tris).", target);
            }
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "Convert STL", ex.Message);
        }
    }

    private readonly record struct StlTriangle(
        float Nx, float Ny, float Nz,
        float X1, float Y1, float Z1,
        float X2, float Y2, float Z2,
        float X3, float Y3, float Z3);

    private static List<StlTriangle> ReadStlTriangles(byte[] bytes)
    {
        var list = new List<StlTriangle>();
        if (bytes.Length >= 84)
        {
            uint triCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(80, 4));
            if (triCount > 0 && 84L + (long)triCount * 50L == bytes.Length)
            {
                int off = 84;
                for (int i = 0; i < triCount; i++)
                {
                    list.Add(new StlTriangle(
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 4, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 8, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 12, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 16, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 20, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 24, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 28, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 32, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 36, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 40, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + 44, 4))));
                    off += 50;
                }
                return list;
            }
        }

        string text = Encoding.UTF8.GetString(bytes);
        var verts = new List<(float X, float Y, float Z)>(3);
        float nx = 0, ny = 0, nz = 0;
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("facet normal ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 5 &&
                    float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float a) &&
                    float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float b) &&
                    float.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float c))
                {
                    nx = a; ny = b; nz = c;
                }
                verts.Clear();
            }
            else if (trimmed.StartsWith("vertex ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 4 &&
                    float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                    float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
                    float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                {
                    verts.Add((x, y, z));
                    if (verts.Count == 3)
                    {
                        list.Add(new StlTriangle(nx, ny, nz, verts[0].X, verts[0].Y, verts[0].Z, verts[1].X, verts[1].Y, verts[1].Z, verts[2].X, verts[2].Y, verts[2].Z));
                        verts.Clear();
                    }
                }
            }
        }
        return list;
    }

    private static void WriteVec3(Span<byte> dest, float x, float y, float z)
    {
        BinaryPrimitives.WriteSingleLittleEndian(dest[..4], x);
        BinaryPrimitives.WriteSingleLittleEndian(dest[4..8], y);
        BinaryPrimitives.WriteSingleLittleEndian(dest[8..12], z);
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                    else inQuotes = false;
                }
                else current.Append(ch);
            }
            else
            {
                if (ch == '"') inQuotes = true;
                else if (ch == ',') { result.Add(current.ToString()); current.Clear(); }
                else current.Append(ch);
            }
        }
        result.Add(current.ToString());
        return result;
    }

    private static string EscapeCsvField(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    public static RadialActionOutcome StripImageMetadata(string sourcePath, string? outputPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new RadialActionOutcome(false, "Strip EXIF", "Source image not found.");

        string ext = Path.GetExtension(sourcePath);
        string targetPath = outputPath ?? BuildNonDestructivePath(sourcePath, "_clean", ext);

        try
        {
            byte[] raw = File.ReadAllBytes(sourcePath);
            if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryStripJpegMetadata(raw, out byte[] cleaned, out int removedSegments))
                    return new RadialActionOutcome(false, "Strip EXIF", "Invalid JPEG structure.");
                File.WriteAllBytes(targetPath, cleaned);
                return new RadialActionOutcome(
                    true,
                    "EXIF Stripped",
                    $"Saved {Path.GetFileName(targetPath)} ({removedSegments} metadata block{(removedSegments == 1 ? "" : "s")} removed).",
                    targetPath);
            }

            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryStripPngMetadata(raw, out byte[] cleaned, out int removedChunks))
                    return new RadialActionOutcome(false, "Strip EXIF", "Invalid PNG structure.");
                File.WriteAllBytes(targetPath, cleaned);
                return new RadialActionOutcome(
                    true,
                    "Metadata Stripped",
                    $"Saved {Path.GetFileName(targetPath)} ({removedChunks} metadata chunk{(removedChunks == 1 ? "" : "s")} removed).",
                    targetPath);
            }

            return new RadialActionOutcome(false, "Strip EXIF", $"Unsupported image format ({ext}); supports JPEG and PNG.");
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "Strip EXIF", ex.Message);
        }
    }

    private static bool TryStripJpegMetadata(byte[] data, out byte[] cleaned, out int removedSegments)
    {
        cleaned = [];
        removedSegments = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return false;

        using var ms = new MemoryStream(data.Length);
        ms.WriteByte(0xFF);
        ms.WriteByte(0xD8);

        int i = 2;
        while (i < data.Length)
        {
            if (data[i] != 0xFF)
            {
                ms.Write(data, i, data.Length - i);
                break;
            }
            while (i < data.Length && data[i] == 0xFF) i++;
            if (i >= data.Length) break;

            byte marker = data[i++];
            if (marker == 0xD9) { ms.WriteByte(0xFF); ms.WriteByte(0xD9); break; }
            if ((marker >= 0xD0 && marker <= 0xD7) || marker == 0x01) { ms.WriteByte(0xFF); ms.WriteByte(marker); continue; }

            if (i + 2 > data.Length) return false;
            int segmentLen = (data[i] << 8) | data[i + 1];
            if (segmentLen < 2 || i + segmentLen > data.Length) return false;

            if (marker == 0xDA)
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(marker);
                ms.Write(data, i, data.Length - i);
                break;
            }

            if (marker is 0xE1 or 0xED or 0xFE) removedSegments++;
            else { ms.WriteByte(0xFF); ms.WriteByte(marker); ms.Write(data, i, segmentLen); }
            i += segmentLen;
        }

        cleaned = ms.ToArray();
        return cleaned.Length >= 4;
    }

    private static bool TryStripPngMetadata(byte[] data, out byte[] cleaned, out int removedChunks)
    {
        cleaned = [];
        removedChunks = 0;
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(sig)) return false;

        using var ms = new MemoryStream(data.Length);
        ms.Write(data, 0, 8);

        int offset = 8;
        while (offset + 12 <= data.Length)
        {
            uint chunkLen = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
            if (chunkLen > int.MaxValue || offset + 12 + (long)chunkLen > data.Length) return false;

            string chunkType = Encoding.ASCII.GetString(data, offset + 4, 4);
            int totalChunkBytes = 12 + (int)chunkLen;

            if (PngMetadataChunks.Contains(chunkType)) removedChunks++;
            else ms.Write(data, offset, totalChunkBytes);

            offset += totalChunkBytes;
            if (chunkType == "IEND") break;
        }

        cleaned = ms.ToArray();
        return cleaned.Length >= 8;
    }

    public static RadialActionOutcome CompressPathsToZip(IReadOnlyList<string> sourcePaths, string? outputZipPath = null)
    {
        if (sourcePaths is null || sourcePaths.Count == 0)
            return new RadialActionOutcome(false, "Compress", "No paths provided.");
        if (sourcePaths.Count == 1)
            return CompressToZip(sourcePaths[0], outputZipPath);

        var valid = sourcePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            .ToList();
        if (valid.Count == 0)
            return new RadialActionOutcome(false, "Compress", "No valid files or folders found.");

        try
        {
            string primary = valid[0];
            string targetZip = outputZipPath ?? BuildNonDestructivePath(primary, "_bundle", ".zip");
            string? targetDir = Path.GetDirectoryName(targetZip);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

            using (var archive = ZipFile.Open(targetZip, ZipArchiveMode.Create))
            {
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string item in valid)
                {
                    if (File.Exists(item))
                    {
                        string entryName = MakeUniqueZipEntryName(Path.GetFileName(item), usedNames);
                        archive.CreateEntryFromFile(item, entryName, CompressionLevel.Optimal);
                    }
                    else if (Directory.Exists(item))
                    {
                        string folderName = new DirectoryInfo(item).Name;
                        foreach (string file in Directory.EnumerateFiles(item, "*", SearchOption.AllDirectories))
                        {
                            string rel = Path.GetRelativePath(item, file).Replace('\\', '/');
                            string entryName = MakeUniqueZipEntryName($"{folderName}/{rel}", usedNames);
                            archive.CreateEntryFromFile(file, entryName, CompressionLevel.Optimal);
                        }
                    }
                }
            }

            long zipBytes = new FileInfo(targetZip).Length;
            return new RadialActionOutcome(true, "Compressed", $"Created {Path.GetFileName(targetZip)} ({valid.Count} items, {FormatBytes(zipBytes)}).", targetZip);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "Compress", ex.Message);
        }
    }

    private static string MakeUniqueZipEntryName(string candidate, HashSet<string> usedNames)
    {
        if (usedNames.Add(candidate)) return candidate;
        string dir = Path.GetDirectoryName(candidate)?.Replace('\\', '/') ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(candidate);
        string ext = Path.GetExtension(candidate);
        for (int i = 2; i < 1000; i++)
        {
            string next = string.IsNullOrEmpty(dir) ? $"{stem} ({i}){ext}" : $"{dir}/{stem} ({i}){ext}";
            if (usedNames.Add(next)) return next;
        }
        string fallback = $"{stem}_{Guid.NewGuid().ToString("N")[..6]}{ext}";
        usedNames.Add(fallback);
        return fallback;
    }

    public static RadialActionOutcome CompressToZip(string sourcePath, string? outputZipPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return new RadialActionOutcome(false, "Compress", "No path provided.");

        bool isFile = File.Exists(sourcePath);
        bool isDir = !isFile && Directory.Exists(sourcePath);
        if (!isFile && !isDir)
            return new RadialActionOutcome(false, "Compress", "File or folder not found.");

        try
        {
            string targetZip = outputZipPath ?? BuildNonDestructivePath(sourcePath, string.Empty, ".zip");
            string? targetDir = Path.GetDirectoryName(targetZip);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

            if (isDir)
                ZipFile.CreateFromDirectory(sourcePath, targetZip, CompressionLevel.Optimal, includeBaseDirectory: true);
            else
            {
                using var archive = ZipFile.Open(targetZip, ZipArchiveMode.Create);
                archive.CreateEntryFromFile(sourcePath, Path.GetFileName(sourcePath), CompressionLevel.Optimal);
            }

            long zipBytes = new FileInfo(targetZip).Length;
            return new RadialActionOutcome(true, "Compressed", $"Created {Path.GetFileName(targetZip)} ({FormatBytes(zipBytes)}).", targetZip);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "Compress", ex.Message);
        }
    }

    public static RadialActionOutcome StageToEphemeralShelf(
        string sourcePath,
        string shelfRoot,
        TimeSpan? ttl = null,
        DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new RadialActionOutcome(false, "1-Hr Shelf", "Only existing files can be staged.");

        try
        {
            Directory.CreateDirectory(shelfRoot);
            DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
            TimeSpan lifetime = ttl ?? TimeSpan.FromHours(1);
            PurgeExpiredShelfItems(shelfRoot, now);

            string originalName = Path.GetFileName(sourcePath);
            string stagedName = $"{now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}_{originalName}";
            string stagedPath = Path.Combine(shelfRoot, stagedName);
            File.Copy(sourcePath, stagedPath, overwrite: true);

            var meta = new EphemeralShelfMetadata(originalName, stagedName, now, now.Add(lifetime));
            File.WriteAllText(stagedPath + ".meta.json", JsonSerializer.Serialize(meta));

            int mins = Math.Max(1, (int)Math.Round(lifetime.TotalMinutes));
            return new RadialActionOutcome(true, "Held on 1-Hr Shelf", $"{originalName} auto-clears in {mins} min.", stagedPath);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "1-Hr Shelf", ex.Message);
        }
    }

    public static int PurgeExpiredShelfItems(string shelfRoot, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(shelfRoot) || !Directory.Exists(shelfRoot)) return 0;

        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        int purged = 0;

        foreach (string metaPath in Directory.EnumerateFiles(shelfRoot, "*.meta.json"))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<EphemeralShelfMetadata>(File.ReadAllText(metaPath));
                if (meta is null || meta.ExpiresUtc <= now)
                {
                    string stagedPath = Path.Combine(shelfRoot, meta?.StagedFileName ?? string.Empty);
                    if (!string.IsNullOrEmpty(meta?.StagedFileName) && File.Exists(stagedPath))
                        File.Delete(stagedPath);
                    File.Delete(metaPath);
                    purged++;
                }
            }
            catch { }
        }

        return purged;
    }

    public static bool TryParseStlBoundingBox(string stlPath, out StlBoundingBox? box)
    {
        box = null;
        if (string.IsNullOrWhiteSpace(stlPath) || !File.Exists(stlPath)) return false;

        try
        {
            var tris = ReadStlTriangles(File.ReadAllBytes(stlPath));
            if (tris.Count == 0) return false;

            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;

            foreach (var t in tris)
            {
                minX = Math.Min(minX, Math.Min(t.X1, Math.Min(t.X2, t.X3)));
                maxX = Math.Max(maxX, Math.Max(t.X1, Math.Max(t.X2, t.X3)));
                minY = Math.Min(minY, Math.Min(t.Y1, Math.Min(t.Y2, t.Y3)));
                maxY = Math.Max(maxY, Math.Max(t.Y1, Math.Max(t.Y2, t.Y3)));
                minZ = Math.Min(minZ, Math.Min(t.Z1, Math.Min(t.Z2, t.Z3)));
                maxZ = Math.Max(maxZ, Math.Max(t.Z1, Math.Max(t.Z2, t.Z3)));
            }

            box = new StlBoundingBox(
                Math.Round(maxX - minX, 2),
                Math.Round(maxY - minY, 2),
                Math.Round(maxZ - minZ, 2),
                tris.Count);
            return true;
        }
        catch { return false; }
    }

    public static string BuildNonDestructivePath(string sourcePath, string suffix, string targetExtension)
    {
        string trimmed = sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string dir = Path.GetDirectoryName(trimmed) ?? string.Empty;
        string stem = Directory.Exists(trimmed)
            ? Path.GetFileName(trimmed)
            : Path.GetFileNameWithoutExtension(trimmed);

        string candidate = Path.Combine(dir, $"{stem}{suffix}{targetExtension}");
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;

        for (int i = 2; i < 1000; i++)
        {
            string numbered = Path.Combine(dir, $"{stem}{suffix}_{i}{targetExtension}");
            if (!File.Exists(numbered) && !Directory.Exists(numbered)) return numbered;
        }

        return Path.Combine(dir, $"{stem}{suffix}_{Guid.NewGuid().ToString("N")[..6]}{targetExtension}");
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }
}
