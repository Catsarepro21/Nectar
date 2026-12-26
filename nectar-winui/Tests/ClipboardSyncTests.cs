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
    public void HmacEnforcesExactSkewWindowBoundaryAndRejectsInvalidTimestamps()
    {
        const string secret = "nectar-test-secret-key";
        var now = DateTimeOffset.FromUnixTimeSeconds(1_760_000_000);
        byte[] payload = Encoding.UTF8.GetBytes("boundary-clip");

        string exactPast = (now.ToUnixTimeSeconds() - ClipboardSyncProtocol.MaxTimestampSkewSeconds).ToString();
        string exactPastSig = ClipboardSyncProtocol.ComputeHmacSignature(secret, exactPast, payload);
        Assert.True(ClipboardSyncProtocol.VerifyHmacSignature(secret, exactPast, exactPastSig, payload, now));

        string exactFuture = (now.ToUnixTimeSeconds() + ClipboardSyncProtocol.MaxTimestampSkewSeconds).ToString();
        string exactFutureSig = ClipboardSyncProtocol.ComputeHmacSignature(secret, exactFuture, payload);
        Assert.True(ClipboardSyncProtocol.VerifyHmacSignature(secret, exactFuture, exactFutureSig, payload, now));

        string justExpired = (now.ToUnixTimeSeconds() - ClipboardSyncProtocol.MaxTimestampSkewSeconds - 1).ToString();
        string justExpiredSig = ClipboardSyncProtocol.ComputeHmacSignature(secret, justExpired, payload);
        Assert.False(ClipboardSyncProtocol.VerifyHmacSignature(secret, justExpired, justExpiredSig, payload, now));

        string justTooFuture = (now.ToUnixTimeSeconds() + ClipboardSyncProtocol.MaxTimestampSkewSeconds + 1).ToString();
        string justTooFutureSig = ClipboardSyncProtocol.ComputeHmacSignature(secret, justTooFuture, payload);
        Assert.False(ClipboardSyncProtocol.VerifyHmacSignature(secret, justTooFuture, justTooFutureSig, payload, now));

        Assert.False(ClipboardSyncProtocol.VerifyHmacSignature(secret, "not-a-timestamp", exactPastSig, payload, now));
        Assert.False(ClipboardSyncProtocol.VerifyHmacSignature(secret, exactPast, "", payload, now));
    }

    [Fact]
    public void ComputePayloadHashMatchesKnownSha256Vector()
    {
        // Standard SHA-256("abc")
        byte[] payload = Encoding.UTF8.GetBytes("abc");
        string hash = ClipboardSyncProtocol.ComputePayloadHash(payload);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hash);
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
