using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave26RadialRingTests
{
    [Theory]
    [InlineData("render_final.png", RadialFileCategory.Image)]
    [InlineData("photo.JPG", RadialFileCategory.Image)]
    [InlineData("clip.mp4", RadialFileCategory.Video)]
    [InlineData("report.pdf", RadialFileCategory.Document)]
    [InlineData("bracket_v2.stl", RadialFileCategory.Model3D)]
    [InlineData("archive.bin", RadialFileCategory.Generic)]
    [InlineData(null, RadialFileCategory.Generic)]
    public void ClassifyFile_MapsExpectedCategory(string? path, RadialFileCategory expected)
    {
        Assert.Equal(expected, RadialRingEngine.ClassifyFile(path));
    }

    [Theory]
    [InlineData("render_final.png", "convert_menu")]
    [InlineData("clip.mp4", "convert_menu")]
    [InlineData("notes.md", "convert_menu")]
    [InlineData("housing.stl", "inspect_3d")]
    [InlineData("mystery.dat", "convert_menu")]
    public void BuildSlicesForFile_AlwaysReturnsSixContextAwareSlices(string fileName, string expectedActionId)
    {
        var slices = RadialRingEngine.BuildSlicesForFile(fileName);
        Assert.Equal(6, slices.Count);
        Assert.Equal(6, slices.Select(s => s.ActionId).Distinct().Count());
        Assert.Contains(slices, s => s.ActionId == expectedActionId);
        Assert.Equal("share", slices[0].ActionId);
        Assert.Equal("Share", slices[0].Label);
        Assert.DoesNotContain(slices, s => s.ActionId == "nekodrop");
    }

    [Fact]
    public void HitTestSlice_CenterHubAndOutsideReturnCancel_WedgesReturnClockwiseIndices()
    {
        // Center cancel hub (< 62) and outside (> 158)
        Assert.Equal(-1, RadialRingEngine.HitTestSlice(0, 0, 62, 158));
        Assert.Equal(-1, RadialRingEngine.HitTestSlice(30, 30, 62, 158));
        Assert.Equal(-1, RadialRingEngine.HitTestSlice(0, -170, 62, 158));

        // 6 wedges centered at -90 (top), -30, +30, +90 (bottom), +150, -150 degrees
        Assert.Equal(0, RadialRingEngine.HitTestSlice(0, -110, 62, 158));     // 12 o'clock
        Assert.Equal(1, RadialRingEngine.HitTestSlice(95, -55, 62, 158));     // 2 o'clock
        Assert.Equal(2, RadialRingEngine.HitTestSlice(95, 55, 62, 158));      // 4 o'clock
        Assert.Equal(3, RadialRingEngine.HitTestSlice(0, 110, 62, 158));      // 6 o'clock
        Assert.Equal(4, RadialRingEngine.HitTestSlice(-95, 55, 62, 158));     // 8 o'clock
        Assert.Equal(5, RadialRingEngine.HitTestSlice(-95, -55, 62, 158));    // 10 o'clock
    }

    [Fact]
    public void ClampRingOrigin_PreventsScreenEdgeClipping()
    {
        var (leftTopX, leftTopY) = RadialRingEngine.ClampRingOrigin(10, 10, 340, 0, 0, 1920, 1040, margin: 12);
        Assert.Equal(12, leftTopX);
        Assert.Equal(12, leftTopY);

        var (rightBotX, rightBotY) = RadialRingEngine.ClampRingOrigin(1910, 1030, 340, 0, 0, 1920, 1040, margin: 12);
        Assert.Equal(1920 - 340 - 12, rightBotX);
        Assert.Equal(1040 - 340 - 12, rightBotY);

        var (midX, midY) = RadialRingEngine.ClampRingOrigin(960, 520, 340, 0, 0, 1920, 1040, margin: 12);
        Assert.Equal(960 - 170, midX);
        Assert.Equal(520 - 170, midY);
    }

    [Fact]
    public void DragShakeDetector_TriggersOnRapidReversals_IgnoresLinearDragAndJitter()
    {
        var detector = new DragShakeDetector(minSwingDip: 36, windowMs: 480, cooldownMs: 900, requiredReversals: 3);

        // Normal linear drag should never trigger
        Assert.False(detector.AddSample(100, 100, 0));
        Assert.False(detector.AddSample(200, 100, 50));
        Assert.False(detector.AddSample(300, 100, 100));
        Assert.False(detector.AddSample(400, 100, 150));

        // Micro-jitter (< threshold) should not trigger
        detector.Reset();
        Assert.False(detector.AddSample(100, 100, 200));
        Assert.False(detector.AddSample(110, 100, 230));
        Assert.False(detector.AddSample(95, 100, 260));
        Assert.False(detector.AddSample(112, 100, 290));

        // Deliberate 3 reversals within 480 ms triggers once, then respects cooldown
        detector.Reset();
        Assert.False(detector.AddSample(500, 300, 1000));
        Assert.False(detector.AddSample(560, 300, 1050)); // +right
        Assert.False(detector.AddSample(500, 300, 1110)); // reversal 1 (left)
        Assert.False(detector.AddSample(560, 300, 1170)); // reversal 2 (right)
        Assert.True(detector.AddSample(500, 300, 1230));  // reversal 3 (left) -> TRIGGER

        // Immediate repeat inside cooldown does not re-trigger
        Assert.False(detector.AddSample(560, 300, 1290));
        Assert.False(detector.AddSample(500, 300, 1340));
        Assert.False(detector.AddSample(560, 300, 1390));
    }

    [Fact]
    public void StripImageMetadata_StripsJpegExifAndCommentNonDestructively()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave26_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string src = Path.Combine(tempDir, "shot.jpg");
            // Minimal valid JPEG: SOI + APP1 (EXIF) + COM + SOS + entropy + EOI
            byte[] jpeg =
            [
                0xFF, 0xD8,
                0xFF, 0xE1, 0x00, 0x08, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
                0xFF, 0xFE, 0x00, 0x06, (byte)'G', (byte)'P', (byte)'S', (byte)'!',
                0xFF, 0xDA, 0x00, 0x04, 0x01, 0x02, 0xAA, 0xBB,
                0xFF, 0xD9
            ];
            File.WriteAllBytes(src, jpeg);

            var outcome = RadialRingEngine.StripImageMetadata(src);
            Assert.True(outcome.Success);
            Assert.NotNull(outcome.OutputPath);
            Assert.True(File.Exists(outcome.OutputPath));
            Assert.Equal(jpeg, File.ReadAllBytes(src)); // Original intact

            byte[] cleaned = File.ReadAllBytes(outcome.OutputPath!);
            Assert.True(cleaned.Length < jpeg.Length);
            Assert.Equal(0xFF, cleaned[0]);
            Assert.Equal(0xD8, cleaned[1]);
            Assert.Equal(0xFF, cleaned[^2]);
            Assert.Equal(0xD9, cleaned[^1]);
            Assert.DoesNotContain((byte)'G', cleaned); // COM payload stripped
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void StripImageMetadata_StripsPngTextAndExifChunksNonDestructively()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave26_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string src = Path.Combine(tempDir, "render_final.png");
            using var ms = new MemoryStream();
            ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            WritePngChunk(ms, "IHDR", new byte[13]);
            WritePngChunk(ms, "tEXt", Encoding.ASCII.GetBytes("Author\0Secret"));
            WritePngChunk(ms, "eXIf", [0x4D, 0x4D, 0x00, 0x2A]);
            WritePngChunk(ms, "IDAT", [0x08, 0x1D, 0x01, 0x00]);
            WritePngChunk(ms, "IEND", []);
            File.WriteAllBytes(src, ms.ToArray());

            var outcome = RadialRingEngine.StripImageMetadata(src);
            Assert.True(outcome.Success);
            Assert.NotNull(outcome.OutputPath);

            byte[] cleaned = File.ReadAllBytes(outcome.OutputPath!);
            string ascii = Encoding.ASCII.GetString(cleaned);
            Assert.Contains("IHDR", ascii);
            Assert.Contains("IDAT", ascii);
            Assert.Contains("IEND", ascii);
            Assert.DoesNotContain("tEXt", ascii);
            Assert.DoesNotContain("eXIf", ascii);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CompressToZip_CreatesValidNonDestructiveArchive()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave26_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string src = Path.Combine(tempDir, "design.txt");
            File.WriteAllText(src, "Nectar radial compress test payload");

            var first = RadialRingEngine.CompressToZip(src);
            Assert.True(first.Success);
            Assert.NotNull(first.OutputPath);
            Assert.True(File.Exists(first.OutputPath));

            using (var archive = ZipFile.OpenRead(first.OutputPath!))
            {
                Assert.Single(archive.Entries);
                Assert.Equal("design.txt", archive.Entries[0].Name);
            }

            // Second run disambiguates non-destructively
            var second = RadialRingEngine.CompressToZip(src);
            Assert.True(second.Success);
            Assert.NotEqual(first.OutputPath, second.OutputPath);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EphemeralShelf_StagesAndPurgesExpiredItems()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave26_" + Guid.NewGuid().ToString("N"));
        string shelfDir = Path.Combine(tempDir, "shelf");
        Directory.CreateDirectory(tempDir);
        try
        {
            string src = Path.Combine(tempDir, "temp_asset.png");
            File.WriteAllBytes(src, [1, 2, 3, 4]);

            var t0 = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var staged = RadialRingEngine.StageToEphemeralShelf(src, shelfDir, TimeSpan.FromHours(1), t0);
            Assert.True(staged.Success);
            Assert.NotNull(staged.OutputPath);
            Assert.True(File.Exists(staged.OutputPath));

            // 30 minutes later: still kept
            Assert.Equal(0, RadialRingEngine.PurgeExpiredShelfItems(shelfDir, t0.AddMinutes(30)));
            Assert.True(File.Exists(staged.OutputPath));

            // 61 minutes later: purged cleanly
            Assert.Equal(1, RadialRingEngine.PurgeExpiredShelfItems(shelfDir, t0.AddMinutes(61)));
            Assert.False(File.Exists(staged.OutputPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TryParseStlBoundingBox_ReadsBothAsciiAndBinaryStl()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave26_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string asciiStl = Path.Combine(tempDir, "part_ascii.stl");
            File.WriteAllText(asciiStl, """
                solid test
                  facet normal 0 0 1
                    outer loop
                      vertex 0 0 0
                      vertex 42.5 0 0
                      vertex 0 20.0 15.25
                    endloop
                  endfacet
                endsolid test
                """);

            Assert.True(RadialRingEngine.TryParseStlBoundingBox(asciiStl, out var asciiBox));
            Assert.NotNull(asciiBox);
            Assert.Equal(42.5, asciiBox!.WidthMm);
            Assert.Equal(20.0, asciiBox.DepthMm);
            Assert.Equal(15.25, asciiBox.HeightMm);
            Assert.Equal(1, asciiBox.TriangleCount);

            string binStl = Path.Combine(tempDir, "part_bin.stl");
            byte[] bin = new byte[84 + 50];
            BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(80, 4), 1);
            // Vertex 1: (10, 5, 2)
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(84 + 12, 4), 10f);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(84 + 16, 4), 5f);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(84 + 20, 4), 2f);
            // Vertex 2: (35, 5, 2)
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(84 + 24, 4), 35f);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(84 + 28, 4), 5f);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(84 + 32, 4), 2f);
            // Vertex 3: (10, 17, 12)
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(84 + 36, 4), 10f);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(84 + 40, 4), 17f);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(84 + 44, 4), 12f);
            File.WriteAllBytes(binStl, bin);

            Assert.True(RadialRingEngine.TryParseStlBoundingBox(binStl, out var binBox));
            Assert.NotNull(binBox);
            Assert.Equal(25.0, binBox!.WidthMm);
            Assert.Equal(12.0, binBox.DepthMm);
            Assert.Equal(10.0, binBox.HeightMm);
            Assert.Equal(1, binBox.TriangleCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void WritePngChunk(MemoryStream ms, string type, byte[] payload)
    {
        byte[] len = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
        ms.Write(len);
        ms.Write(Encoding.ASCII.GetBytes(type));
        ms.Write(payload);
        ms.Write([0, 0, 0, 0]); // placeholder CRC for chunk structure test
    }
}
