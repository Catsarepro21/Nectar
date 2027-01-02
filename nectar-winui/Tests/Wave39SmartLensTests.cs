using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public class Wave39SmartLensTests
{
    [Fact]
    public void SmartLens_ConvertsCurrencyAndUnitsInline()
    {
        var res = SmartLensEngine.Analyze("Total: $49.99 · Weight 10 lb");

        var currency = Assert.Single(res.Matches, m => m.Kind == SmartLensMatchKind.Currency);
        Assert.Contains("EUR", currency.DisplayText);
        Assert.Contains("SAR", currency.DisplayText);

        var unit = Assert.Single(res.Matches, m => m.Kind == SmartLensMatchKind.Unit);
        Assert.Contains("4.54 kg", unit.DisplayText);
    }

    [Fact]
    public void SmartLens_ConvertsTimezoneDeterministically()
    {
        var utcPlus3 = TimeZoneInfo.CreateCustomTimeZone("TestUTC3", TimeSpan.FromHours(3), "UTC+3", "UTC+3");
        var res = SmartLensEngine.Analyze(
            "Launch livestream at 3:00 PM PST",
            localTimeZone: utcPlus3,
            referenceNow: new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.FromHours(3)));

        var tz = Assert.Single(res.Matches, m => m.Kind == SmartLensMatchKind.Timezone);
        Assert.Equal("2:00 AM", tz.CopyValue);
        Assert.Contains("2:00 AM local", tz.DisplayText);
    }

    [Fact]
    public void SmartLens_StripsTrackingParams_ButPreservesFunctionalAndSignedUrls()
    {
        string dirty = "https://www.youtube.com/watch?v=dQw4w9WgXcQ&si=abc123&utm_source=twitter&fbclid=xyz";
        string clean = SmartLensEngine.StripTrackingParameters(dirty);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", clean);

        string signed = "https://cdn.example.com/file.zip?X-Amz-Signature=deadbeef&utm_medium=email";
        Assert.Equal(signed, SmartLensEngine.StripTrackingParameters(signed));
    }

    [Fact]
    public void SmartLens_EvaluatesMathAndPercentExpressions()
    {
        var pct = SmartLensEngine.Analyze("Discount: 15% of 240");
        var pctMatch = Assert.Single(pct.Matches, m => m.Kind == SmartLensMatchKind.Math);
        Assert.Equal("36", pctMatch.CopyValue);

        var mult = SmartLensEngine.Analyze("Width: 128 * 4.5");
        var multMatch = Assert.Single(mult.Matches, m => m.Kind == SmartLensMatchKind.Math);
        Assert.Equal("576", multMatch.CopyValue);
    }

    [Fact]
    public void SmartLens_SamplesDominantColorAndWcagContrast()
    {
        // 4x4 pure white BGRA buffer
        byte[] white = new byte[4 * 4 * 4];
        Array.Fill(white, (byte)255);

        var res = SmartLensEngine.Analyze(null, white, 4, 4);
        Assert.Equal("#FFFFFF", res.DominantHex);
        Assert.InRange(res.DominantContrastOnBlack, 20.9, 21.1);
        Assert.InRange(res.DominantContrastOnWhite, 0.99, 1.01);
    }

    [Fact]
    public void SmartLens_PixelateBgra_AveragesMosaicBlockCleanly()
    {
        // 4x4 image: half black (0,0,0), half white (255,255,255) -> average ~127 across the 4x4 block
        int w = 4, h = 4;
        byte[] src = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            byte v = i < 8 ? (byte)0 : (byte)255;
            src[i * 4] = v;
            src[i * 4 + 1] = v;
            src[i * 4 + 2] = v;
            src[i * 4 + 3] = 255;
        }

        byte[] redacted = SmartLensEngine.PixelateBgra(src, w, h, blockSize: 4);
        Assert.Equal(src.Length, redacted.Length);
        Assert.InRange(redacted[0], 126, 128);
        Assert.Equal(redacted[0], redacted[(w * h - 1) * 4]);
        Assert.Equal(255, redacted[3]);
    }
}
