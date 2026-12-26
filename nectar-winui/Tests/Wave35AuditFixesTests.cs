using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave35AuditFixesTests
{
    [Fact]
    public void IzzyPetEngine_TransitionsToSleeping_OnFocusOrIdle()
    {
        var idleCtx = new IzzyInputContext(
            IsGamingActive: false,
            HasPendingAlertOrApproval: false,
            IsAgentOrBuildRunning: false,
            IsDraggingOrHoveringNotch: false,
            IsFocusTimerActive: false,
            IdleSeconds: 50.0,
            TickMs: 1000);

        var idleFrame = IzzyPetEngine.BuildFrame(idleCtx);
        Assert.Equal(IzzyMood.Sleeping, idleFrame.Mood);
        Assert.True(idleFrame.EyesClosed);

        var focusCtx = idleCtx with { IdleSeconds = 0.0, IsFocusTimerActive = true };
        var focusFrame = IzzyPetEngine.BuildFrame(focusCtx);
        Assert.Equal(IzzyMood.Sleeping, focusFrame.Mood);
        Assert.True(focusFrame.EyesClosed);
    }

    [Fact]
    public void IzzyPetEngine_PurrMessages_UseCorrectPronouns()
    {
        for (int i = 0; i < 16; i++)
        {
            string msg = IzzyPetEngine.PickPurrMessage(i);
            Assert.DoesNotContain("her tail", msg, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SpringMath_ConvergesCleanlyToZeroOffset()
    {
        double pos = -13.0;
        double vel = 0.0;
        for (int i = 0; i < 240; i++)
        {
            SpringMath.Step(ref pos, ref vel, 0.0, SpringMath.CollapseOmega, SpringMath.CollapseZeta, 1.0 / 180.0);
        }
        Assert.InRange(pos, -0.05, 0.05);
    }
}
