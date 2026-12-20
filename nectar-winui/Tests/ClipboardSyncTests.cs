using System.Text;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class ClipboardSyncTests
{
    [Fact]
    public void HmacSignatureVerifiesValidPayloadAndRejectsTampering()
    {
        const string secret = "nectar-test-secret-key";
        var now = DateTimeOffset.FromUnixTimeSeconds(1_760_000_000);
        string ts = now.ToUnixTimeSeconds().ToString();
        byte[] payload = Encoding.UTF8.GetBytes("Hello from Windows to Mac Universal Clipboard");

        string sig = ClipboardSyncProtocol.ComputeHmacSignature(secret, ts, payload);
        Assert.True(ClipboardSyncProtocol.VerifyHmacSignature(secret, ts, sig, payload, now));

        byte[] tampered = Encoding.UTF8.GetBytes("Hello from Windows to Mac Universal Clipboard!");
        Assert.False(ClipboardSyncProtocol.VerifyHmacSignature(secret, ts, sig, tampered, now));
        Assert.False(ClipboardSyncProtocol.VerifyHmacSignature("wrong-secret", ts, sig, payload, now));
    }

    [Fact]
    public void HmacRejectsStaleOrFutureReplayTimestamps()
    {
        const string secret = "nectar-test-secret-key";
        var now = DateTimeOffset.FromUnixTimeSeconds(1_760_000_000);
        byte[] payload = Encoding.UTF8.GetBytes("clip");

        string staleTs = (now.ToUnixTimeSeconds() - 120).ToString();
        string staleSig = ClipboardSyncProtocol.ComputeHmacSignature(secret, staleTs, payload);
        Assert.False(ClipboardSyncProtocol.VerifyHmacSignature(secret, staleTs, staleSig, payload, now));

        string futureTs = (now.ToUnixTimeSeconds() + 120).ToString();
        string futureSig = ClipboardSyncProtocol.ComputeHmacSignature(secret, futureTs, payload);
        Assert.False(ClipboardSyncProtocol.VerifyHmacSignature(secret, futureTs, futureSig, payload, now));
    }

    [Fact]
    public void NormalizePeerUrlAddsSchemeAndTrimsTrailingSlash()
    {
        Assert.Equal("http://100.75.1.10:52917", ClipboardSyncProtocol.NormalizePeerUrl("100.75.1.10:52917/"));
        Assert.Equal("https://mac.tailnet.ts.net", ClipboardSyncProtocol.NormalizePeerUrl("  https://mac.tailnet.ts.net/// "));
        Assert.Equal(string.Empty, ClipboardSyncProtocol.NormalizePeerUrl("   "));
    }

    [Fact]
    public void GenerateSharedSecretProducesUrlSafeRandomTokens()
    {
        string a = ClipboardSyncProtocol.GenerateSharedSecret();
        string b = ClipboardSyncProtocol.GenerateSharedSecret();
        Assert.True(a.Length >= 32);
        Assert.NotEqual(a, b);
        Assert.DoesNotContain("+", a);
        Assert.DoesNotContain("/", a);
    }
}
