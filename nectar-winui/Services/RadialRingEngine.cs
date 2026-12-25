using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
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

    /// <summary>
    /// Feeds a cursor sample while the primary mouse button is held down.
    /// Returns true once when a shake gesture is recognized.
    /// </summary>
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
/// Pure-C# geometry, context routing, and non-destructive local file actions for Nectar's Radial Quick-Action Ring.
/// </summary>
public static class RadialRingEngine
{
    public const int DefaultSliceCount = 6;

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
        ".pdf", ".docx", ".doc", ".md", ".txt", ".xlsx", ".pptx", ".csv", ".json", ".rtf"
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
                new("nekodrop", "NekoDrop", "Send to nearby device", "\uE724"),
                new("strip_exif", "Strip EXIF", "Save metadata-free copy", "\uE72E"),
                new("photoshop", "Photoshop", "Open or run action", "\uE790"),
                new("compress", "Compress", "Create compact .zip", "\uF012"),
                new("shelf_1hr", "1-Hr Shelf", "Temporary 60m hold", "\uE823"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8")
            ],
            RadialFileCategory.Video =>
            [
                new("nekodrop", "NekoDrop", "Send to nearby device", "\uE724"),
                new("compress", "Compress", "Create compact .zip", "\uF012"),
                new("shelf_1hr", "1-Hr Shelf", "Temporary 60m hold", "\uE823"),
                new("media_encoder", "Media Queue", "Open in Media Encoder", "\uE714"),
                new("open_folder", "Open Folder", "Reveal in Explorer", "\uE8B7"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8")
            ],
            RadialFileCategory.Document =>
            [
                new("nekodrop", "NekoDrop", "Send to nearby device", "\uE724"),
                new("notion_drop", "Notion", "Stage for Notion drop", "\uE70F"),
                new("compress", "Compress", "Create compact .zip", "\uF012"),
                new("shelf_1hr", "1-Hr Shelf", "Temporary 60m hold", "\uE823"),
                new("open_folder", "Open Folder", "Reveal in Explorer", "\uE8B7"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8")
            ],
            RadialFileCategory.Model3D =>
            [
                new("inspect_3d", "Inspect Size", "Read STL bounds (mm)", "\uE809"),
                new("nekodrop", "NekoDrop", "Send to nearby device", "\uE724"),
                new("compress", "Compress", "Create compact .zip", "\uF012"),
                new("shelf_1hr", "1-Hr Shelf", "Temporary 60m hold", "\uE823"),
                new("open_folder", "Open Folder", "Reveal in Explorer", "\uE8B7"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8")
            ],
            _ =>
            [
                new("nekodrop", "NekoDrop", "Send to nearby device", "\uE724"),
                new("compress", "Compress", "Create compact .zip", "\uF012"),
                new("shelf_1hr", "1-Hr Shelf", "Temporary 60m hold", "\uE823"),
                new("open_folder", "Open Folder", "Reveal in Explorer", "\uE8B7"),
                new("copy_path", "Copy Path", "Copy file path", "\uE8C8"),
                new("stage_drop", "Drop Tray", "Stage in Notch Drop", "\uE896")
            ]
        };
    }

    /// <summary>
    /// Polar hit-testing for the radial ring. Slice 0 is centered at 12 o'clock (-90 deg) and proceeds clockwise.
    /// Returns -1 when inside the center cancel hub or outside the ring outer radius.
    /// </summary>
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
        // Atan2 returns 0 at 3 o'clock; add 90 deg so 12 o'clock is 0 deg, then shift by half a slice.
        double angleDeg = (Math.Atan2(dy, dx) * 180.0 / Math.PI) + 90.0 + (stepDeg * 0.5);
        angleDeg = ((angleDeg % 360.0) + 360.0) % 360.0;
        int index = (int)Math.Floor(angleDeg / stepDeg);
        return Math.Clamp(index, 0, sliceCount - 1);
    }

    /// <summary>
    /// Computes the top-left window coordinate so the ring centers on the cursor without clipping off the monitor.
    /// </summary>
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
    /// Non-destructively strips EXIF/XMP/IPTC/comment metadata from JPEG or PNG files,
    /// writing a clean sibling file (&lt;stem&gt;_clean&lt;ext&gt;).
    /// </summary>
    public static RadialActionOutcome StripImageMetadata(string sourcePath, string? outputPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return new RadialActionOutcome(false, "Strip EXIF", "Source image not found.");
        }

        string ext = Path.GetExtension(sourcePath);
        string targetPath = outputPath ?? BuildNonDestructivePath(sourcePath, "_clean", ext);

        try
        {
            byte[] raw = File.ReadAllBytes(sourcePath);
            if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryStripJpegMetadata(raw, out byte[] cleaned, out int removedSegments))
                {
                    return new RadialActionOutcome(false, "Strip EXIF", "Invalid JPEG structure.");
                }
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
                {
                    return new RadialActionOutcome(false, "Strip EXIF", "Invalid PNG structure.");
                }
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
                // Raw entropy data fallback
                ms.Write(data, i, data.Length - i);
                break;
            }

            while (i < data.Length && data[i] == 0xFF) i++;
            if (i >= data.Length) break;

            byte marker = data[i++];

            // EOI or standalone markers (RST0..7, TEM)
            if (marker == 0xD9)
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(0xD9);
                break;
            }
            if ((marker >= 0xD0 && marker <= 0xD7) || marker == 0x01)
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(marker);
                continue;
            }

            if (i + 2 > data.Length) return false;
            int segmentLen = (data[i] << 8) | data[i + 1];
            if (segmentLen < 2 || i + segmentLen > data.Length) return false;

            // SOS (Start of Scan): copy header and all remaining image data verbatim
            if (marker == 0xDA)
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(marker);
                ms.Write(data, i, data.Length - i);
                break;
            }

            // Strip APP1 (EXIF/XMP), APP13 (IPTC/Photoshop), COM (comments)
            bool strip = marker is 0xE1 or 0xED or 0xFE;
            if (strip)
            {
                removedSegments++;
            }
            else
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(marker);
                ms.Write(data, i, segmentLen);
            }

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

            if (PngMetadataChunks.Contains(chunkType))
            {
                removedChunks++;
            }
            else
            {
                ms.Write(data, offset, totalChunkBytes);
            }

            offset += totalChunkBytes;
            if (chunkType == "IEND") break;
        }

        cleaned = ms.ToArray();
        return cleaned.Length >= 8;
    }

    /// <summary>
    /// Non-destructively compresses a file or directory into a sibling .zip archive.
    /// </summary>
    public static RadialActionOutcome CompressToZip(string sourcePath, string? outputZipPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return new RadialActionOutcome(false, "Compress", "No path provided.");
        }

        bool isFile = File.Exists(sourcePath);
        bool isDir = !isFile && Directory.Exists(sourcePath);
        if (!isFile && !isDir)
        {
            return new RadialActionOutcome(false, "Compress", "File or folder not found.");
        }

        try
        {
            string targetZip = outputZipPath ?? BuildNonDestructivePath(sourcePath, string.Empty, ".zip");
            string? targetDir = Path.GetDirectoryName(targetZip);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

            if (isDir)
            {
                ZipFile.CreateFromDirectory(sourcePath, targetZip, CompressionLevel.Optimal, includeBaseDirectory: true);
            }
            else
            {
                using var archive = ZipFile.Open(targetZip, ZipArchiveMode.Create);
                archive.CreateEntryFromFile(sourcePath, Path.GetFileName(sourcePath), CompressionLevel.Optimal);
            }

            long zipBytes = new FileInfo(targetZip).Length;
            return new RadialActionOutcome(
                true,
                "Compressed",
                $"Created {Path.GetFileName(targetZip)} ({FormatBytes(zipBytes)}).",
                targetZip);
        }
        catch (Exception ex)
        {
            return new RadialActionOutcome(false, "Compress", ex.Message);
        }
    }

    /// <summary>
    /// Copies a file into Nectar's 1-hour ephemeral holding shelf with an expiry sidecar.
    /// </summary>
    public static RadialActionOutcome StageToEphemeralShelf(
        string sourcePath,
        string shelfRoot,
        TimeSpan? ttl = null,
        DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return new RadialActionOutcome(false, "1-Hr Shelf", "Only existing files can be staged.");
        }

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
            return new RadialActionOutcome(
                true,
                "Held on 1-Hr Shelf",
                $"{originalName} auto-clears in {mins} min.",
                stagedPath);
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
                    {
                        File.Delete(stagedPath);
                    }
                    File.Delete(metaPath);
                    purged++;
                }
            }
            catch
            {
                // Ignore transient file lock; next pass will clean up
            }
        }

        return purged;
    }

    /// <summary>
    /// Reads exact bounding-box dimensions (mm) from a binary or ASCII .stl mesh file.
    /// </summary>
    public static bool TryParseStlBoundingBox(string stlPath, out StlBoundingBox? box)
    {
        box = null;
        if (string.IsNullOrWhiteSpace(stlPath) || !File.Exists(stlPath)) return false;

        try
        {
            byte[] bytes = File.ReadAllBytes(stlPath);
            if (bytes.Length >= 84)
            {
                uint triCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(80, 4));
                long expectedBinaryLen = 84L + (long)triCount * 50L;
                if (triCount > 0 && expectedBinaryLen == bytes.Length)
                {
                    return TryParseBinaryStl(bytes, (int)triCount, out box);
                }
            }

            return TryParseAsciiStl(Encoding.UTF8.GetString(bytes), out box);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseBinaryStl(byte[] bytes, int triCount, out StlBoundingBox? box)
    {
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;

        int offset = 84;
        for (int t = 0; t < triCount; t++)
        {
            int vOff = offset + 12; // skip 12-byte normal
            for (int v = 0; v < 3; v++)
            {
                float x = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(vOff, 4));
                float y = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(vOff + 4, 4));
                float z = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(vOff + 8, 4));
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
                vOff += 12;
            }
            offset += 50;
        }

        box = new StlBoundingBox(
            Math.Round(maxX - minX, 2),
            Math.Round(maxY - minY, 2),
            Math.Round(maxZ - minZ, 2),
            triCount);
        return true;
    }

    private static bool TryParseAsciiStl(string text, out StlBoundingBox? box)
    {
        box = null;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
        int vertices = 0;

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("vertex ", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;
            if (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
                double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
            {
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
                vertices++;
            }
        }

        if (vertices < 3) return false;
        box = new StlBoundingBox(
            Math.Round(maxX - minX, 2),
            Math.Round(maxY - minY, 2),
            Math.Round(maxZ - minZ, 2),
            vertices / 3);
        return true;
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
