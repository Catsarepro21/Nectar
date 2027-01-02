using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class PhoneHandoffTests
{
    [Fact]
    public void InterpolationHasExactEndpointsAndReversesFromCurrentRect()
    {
        var anchor = new PhoneRect(-700, 32, 304, 668);
        var target = new PhoneRect(-360, 80, 346, 760);
        Assert.Equal(anchor, PhoneHandoffMath.Interpolate(anchor, target, 0));
        Assert.Equal(target, PhoneHandoffMath.Interpolate(anchor, target, 1));
        var middle = PhoneHandoffMath.Interpolate(anchor, target, .45);
        Assert.Equal(middle, PhoneHandoffMath.Interpolate(middle, anchor, 0));
        Assert.Equal(anchor, PhoneHandoffMath.Interpolate(middle, anchor, 1));
        Assert.InRange(middle.Width, anchor.Width, target.Width);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SpringSettlesMonotonicallyInBoundedInterval(bool dismiss)
    {
        double previous = 0;
        for (int i = 0; i <= 240; i++)
        {
            double sample = PhoneHandoffMath.Progress(i / 240d, dismiss);
            Assert.InRange(sample, 0, 1);
            // Expand has a slight damped overshoot; the normalized trajectory clamps it.
            Assert.True(sample >= previous - .02);
            previous = sample;
        }
        Assert.Equal(1, PhoneHandoffMath.Progress(1, dismiss));
        Assert.Equal(240, PhoneHandoffMath.DurationMs);
    }

    [Fact]
    public void AnchorKeepsTheProxyInsideNegativeOriginMonitor()
    {
        var work = new PhoneRect(-1920, 0, 1920, 1040);
        var trigger = new PhoneRect(-965, 0, 70, 32);
        var target = new PhoneRect(-370, 160, 346, 760);
        var anchor = PhoneHandoffMath.NearAnchor(trigger, target, work);
        Assert.InRange(anchor.Left, work.Left, work.Right - anchor.Width);
        Assert.InRange(anchor.Top, work.Top, work.Bottom - anchor.Height);
        Assert.Equal((int)Math.Round(target.Width * .88), anchor.Width);
        Assert.Equal((int)Math.Round(target.Height * .88), anchor.Height);
        Assert.Equal(trigger.Bottom, anchor.Top);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void ReducedMotionOrGamingBypassesProxy(bool reduced, bool gaming, bool expected) =>
        Assert.Equal(expected, PhoneHandoffMath.UseProxy(reduced, gaming));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CloakLeaseAlwaysUncloaksAfterExceptionOrCancellation(bool cancelled)
    {
        bool cloaked = false;
        int uncloaks = 0;
        var lease = new PhoneCloakLease(cloak =>
        {
            cloaked = cloak;
            if (!cloak) uncloaks++;
            return true;
        });
        Assert.ThrowsAny<Exception>((Action)(() =>
        {
            using (lease)
            {
                Assert.True(lease.TryAcquire());
                Assert.True(cloaked);
                if (cancelled) throw new OperationCanceledException();
                throw new InvalidOperationException("thumbnail failed");
            }
        }));
        Assert.False(cloaked);
        lease.Dispose();
        Assert.Equal(1, uncloaks);
    }

    [Fact]
    public void FailedAcquisitionStillReleasesAndRetriesTransientFailure()
    {
        int releases = 0;
        using (var lease = new PhoneCloakLease(cloak =>
        {
            if (cloak) throw new InvalidOperationException("partial failure");
            return ++releases == 2;
        }))
            Assert.False(lease.TryAcquire());
        Assert.Equal(2, releases);
    }
}
