using System.Buffers.Binary;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave27ConvertAndDimmerTests
{
    [Theory]
    [InlineData("photo.png", "conv_webp")]
    [InlineData("clip.mp4", "conv_fit10mb")]
    [InlineData("notes.md", "conv_md_html")]
    [InlineData("part.stl", "conv_stl_bin")]
    [InlineData("archive.bin", "conv_sha256")]
    public void BuildConvertSubSlices_ReturnsSixContextSpecificConvertTargets(string fileName, string expectedAction)
    {
        var slices = RadialRingEngine.BuildConvertSubSlices(fileName);
        Assert.Equal(6, slices.Count);
        Assert.Equal(6, slices.Select(s => s.ActionId).Distinct().Count());
        Assert.Contains(slices, s => s.ActionId == expectedAction);
    }

    [Fact]
    public void PackPngAsIco_ProducesValidIconHeaderAndPayload()
    {
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03, 0x04];
        byte[] ico = RadialRingEngine.PackPngAsIco(fakePng, 256, 256);

        Assert.Equal(22 + fakePng.Length, ico.Length);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(0, 2))); // reserved
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2, 2))); // type = icon
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4, 2))); // count = 1
        Assert.Equal(0, ico[6]); // 256 encodes as 0
        Assert.Equal(0, ico[7]);
        Assert.Equal((uint)fakePng.Length, BinaryPrimitives.ReadUInt32LittleEndian(ico.AsSpan(14, 4)));
        Assert.Equal(22u, BinaryPrimitives.ReadUInt32LittleEndian(ico.AsSpan(18, 4)));
        Assert.Equal(fakePng, ico[22..]);
    }

    [Fact]
    public void ConvertMarkdownToHtml_GeneratesStandaloneObsidianHtml()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave27_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string mdPath = Path.Combine(tempDir, "notes.md");
            File.WriteAllText(mdPath, "# Hello Nectar\n\n- Item one\n- Item two\n");

            var outcome = RadialRingEngine.ConvertMarkdownToHtml(mdPath);
            Assert.True(outcome.Success);
            Assert.NotNull(outcome.OutputPath);
            string html = File.ReadAllText(outcome.OutputPath!);
            Assert.Contains("<h1>Hello Nectar</h1>", html);
            Assert.Contains("<li>Item one</li>", html);
            Assert.Contains("<!DOCTYPE html>", html);
        }
        finally { Directory.Delete(tempDir, recursive: true); }
    }

    [Fact]
    public void ConvertCsvAndJson_RoundTripsCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave27_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string csvPath = Path.Combine(tempDir, "parts.csv");
            File.WriteAllText(csvPath, "Name,Qty,Note\n\"Bolt, M3\",12,Stainless\nNut,12,Nyloc\n");

            var toJson = RadialRingEngine.ConvertCsvOrJson(csvPath);
            Assert.True(toJson.Success);
            Assert.NotNull(toJson.OutputPath);
            string json = File.ReadAllText(toJson.OutputPath!);
            Assert.Contains("Bolt, M3", json);

            var backToCsv = RadialRingEngine.ConvertCsvOrJson(toJson.OutputPath!);
            Assert.True(backToCsv.Success);
            Assert.NotNull(backToCsv.OutputPath);
            string csvOut = File.ReadAllText(backToCsv.OutputPath!);
            Assert.Contains("\"Bolt, M3\"", csvOut);
            Assert.Contains("Nyloc", csvOut);
        }
        finally { Directory.Delete(tempDir, recursive: true); }
    }

    [Fact]
    public void ConvertStlFormat_RoundTripsAsciiToBinaryAndBack()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave27_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string asciiStl = Path.Combine(tempDir, "cube.stl");
            File.WriteAllText(asciiStl, """
                solid cube
                  facet normal 0 0 1
                    outer loop
                      vertex 0 0 0
                      vertex 20 0 0
                      vertex 0 10 5
                    endloop
                  endfacet
                endsolid cube
                """);

            var binRes = RadialRingEngine.ConvertStlFormat(asciiStl, toBinary: true);
            Assert.True(binRes.Success);
            Assert.Equal(84 + 50, new FileInfo(binRes.OutputPath!).Length);

            var ascRes = RadialRingEngine.ConvertStlFormat(binRes.OutputPath!, toBinary: false);
            Assert.True(ascRes.Success);
            Assert.True(RadialRingEngine.TryParseStlBoundingBox(ascRes.OutputPath!, out var box));
            Assert.Equal(20.0, box!.WidthMm);
            Assert.Equal(10.0, box.DepthMm);
            Assert.Equal(5.0, box.HeightMm);
        }
        finally { Directory.Delete(tempDir, recursive: true); }
    }

    [Fact]
    public void Base64Sha256AndBitrateHelpers_ProduceExpectedValues()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave27_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string src = Path.Combine(tempDir, "hello.txt");
            File.WriteAllText(src, "nectar");

            var b64 = RadialRingEngine.EncodeFileToBase64(src);
            Assert.True(b64.Success);
            Assert.Equal(Convert.ToBase64String("nectar"u8.ToArray()), File.ReadAllText(b64.OutputPath!));

            var sha = RadialRingEngine.ComputeSha256Hex(src);
            Assert.True(sha.Success);
            Assert.Equal(64, sha.Detail.Length);

            int kbps = RadialRingEngine.ComputeTargetVideoBitrateKbps(durationSeconds: 30, targetMegabytes: 9.5, audioKbps: 96);
            Assert.InRange(kbps, 2000, 3000);
        }
        finally { Directory.Delete(tempDir, recursive: true); }
    }

    [Fact]
    public void DisplayBrightnessEngine_SplitsHardwareAndSubZeroVeilSafely()
    {
        var full = DisplayBrightnessEngine.SplitUnifiedLevel(100);
        Assert.Equal(100, full.HardwarePercent);
        Assert.Equal(0.0, full.VeilOpacity);
        Assert.Equal(0, full.VeilAlphaByte);
        Assert.False(full.IsSubZero);

        var zero = DisplayBrightnessEngine.SplitUnifiedLevel(0);
        Assert.Equal(0, zero.HardwarePercent);
        Assert.Equal(0.0, zero.VeilOpacity);
        Assert.False(zero.IsSubZero);

        var midNight = DisplayBrightnessEngine.SplitUnifiedLevel(-40);
        Assert.Equal(0, midNight.HardwarePercent);
        Assert.Equal(0.40, midNight.VeilOpacity);
        Assert.True(midNight.IsSubZero);
        Assert.InRange(midNight.VeilAlphaByte, (byte)95, (byte)110);

        // Even below -80 clamp, veil never exceeds 0.80 so user cannot black out their own screen
        var deepNight = DisplayBrightnessEngine.SplitUnifiedLevel(-150);
        Assert.Equal(-80, deepNight.UnifiedLevel);
        Assert.Equal(0, deepNight.HardwarePercent);
        Assert.Equal(0.80, deepNight.VeilOpacity);
        Assert.Equal(204, deepNight.VeilAlphaByte);
    }

    [Fact]
    public void DisplayBrightnessEngine_TrackMappingAndInputLabelsWork()
    {
        Assert.Equal(100, DisplayBrightnessEngine.LevelFromTrackY(0, 148));
        Assert.Equal(-80, DisplayBrightnessEngine.LevelFromTrackY(148, 148));
        Assert.Equal(1.0, DisplayBrightnessEngine.FillRatioFromLevel(100));
        Assert.Equal(0.0, DisplayBrightnessEngine.FillRatioFromLevel(-80));
        Assert.Equal("DP 1", DisplayBrightnessEngine.GetInputSourceLabel(0x0F));
        Assert.Equal("HDMI 1", DisplayBrightnessEngine.GetInputSourceLabel(0x11));
        Assert.Equal("USB-C", DisplayBrightnessEngine.GetInputSourceLabel(0x1B));
    }

    [Fact]
    public void DdcWriteThrottler_CoalescesRapidScrubsAndRespectsForce()
    {
        var throttler = new DdcWriteThrottler(minIntervalMs: 65);
        Assert.True(throttler.ShouldDispatch(50, nowMs: 1000));
        Assert.False(throttler.ShouldDispatch(52, nowMs: 1020)); // too soon
        Assert.False(throttler.ShouldDispatch(50, nowMs: 1100)); // duplicate value
        Assert.True(throttler.ShouldDispatch(55, nowMs: 1070));  // interval elapsed & new value
        Assert.True(throttler.ShouldDispatch(55, nowMs: 1075, force: true)); // release force
    }
}
