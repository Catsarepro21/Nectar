using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class OtpCodeExtractorTests
{
    [Fact]
    public void ExtractsGooglePrefixCode()
    {
        Assert.Equal("482910", OtpCodeExtractor.TryExtract("G-482910 is your Google verification code."));
    }

    [Fact]
    public void ExtractsKeywordAndHyphenatedSixDigitCodes()
    {
        Assert.Equal("739204", OtpCodeExtractor.TryExtract("Your login verification code is 739-204. Expires in 5m."));
        Assert.Equal("739204", OtpCodeExtractor.TryExtract("Your login verification code is 739 204."));
        Assert.Equal("739204", OtpCodeExtractor.TryExtract("739-204 is your verification code."));
        Assert.Equal("8142", OtpCodeExtractor.TryExtract("Your one-time PIN: 8142"));
    }

    [Fact]
    public void ExtractsCodeBeforeKeyword()
    {
        Assert.Equal("591028", OtpCodeExtractor.TryExtract("591028 is your GitHub 2FA passcode."));
    }

    [Fact]
    public void ContinuesPastYearOrOrderNumberToRealOtp()
    {
        Assert.Equal("482913", OtpCodeExtractor.TryExtract("Security code 2026: your code is 482913."));
        Assert.Equal("918273", OtpCodeExtractor.TryExtract("Order #102938 confirmed. Use 918273 to verify."));
    }

    [Fact]
    public void RejectsYearsOrdersZipErrorPromoUnitsAndPhoneNumbers()
    {
        Assert.Null(OtpCodeExtractor.TryExtract("Security code update for 2026 release notes."));
        Assert.Null(OtpCodeExtractor.TryExtract("Order #482910 has shipped via UPS."));
        Assert.Null(OtpCodeExtractor.TryExtract("Updated theme accent to #389210."));
        Assert.Null(OtpCodeExtractor.TryExtract("Call +1-555-867-5309 for support."));
        Assert.Null(OtpCodeExtractor.TryExtract("Zip code: 94043"));
        Assert.Null(OtpCodeExtractor.TryExtract("Error code 00054321 occurred."));
        Assert.Null(OtpCodeExtractor.TryExtract("Width is 123456px and token ABC123456."));
    }

    [Fact]
    public void ExtractsStandaloneSixDigitOtpWhenClean()
    {
        Assert.Equal("904127", OtpCodeExtractor.TryExtract("Apple ID: 904127"));
    }
}
