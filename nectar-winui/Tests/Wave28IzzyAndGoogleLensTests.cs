using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave28IzzyAndGoogleLensTests
{
    [Fact]
    public void IzzyPetEngine_PrioritizesMoodsDeterministically()
    {
        Assert.Equal(IzzyMood.GamingHidden, IzzyPetEngine.EvaluateMood(
            new IzzyInputContext(IsGamingActive: true, HasPendingAlertOrApproval: true, IsAgentOrBuildRunning: true, IsDraggingOrHoveringNotch: true, IsFocusTimerActive: false, IdleSeconds: 0)));

        Assert.Equal(IzzyMood.Alert, IzzyPetEngine.EvaluateMood(
            new IzzyInputContext(false, HasPendingAlertOrApproval: true, IsAgentOrBuildRunning: true, IsDraggingOrHoveringNotch: false, IsFocusTimerActive: false, IdleSeconds: 0)));

        Assert.Equal(IzzyMood.Working, IzzyPetEngine.EvaluateMood(
            new IzzyInputContext(false, false, IsAgentOrBuildRunning: true, IsDraggingOrHoveringNotch: false, IsFocusTimerActive: false, IdleSeconds: 0)));

        Assert.Equal(IzzyMood.WatchingCursor, IzzyPetEngine.EvaluateMood(
            new IzzyInputContext(false, false, false, IsDraggingOrHoveringNotch: true, IsFocusTimerActive: false, IdleSeconds: 0)));

        Assert.Equal(IzzyMood.Sleeping, IzzyPetEngine.EvaluateMood(
            new IzzyInputContext(false, false, false, false, IsFocusTimerActive: false, IdleSeconds: 60)));

        Assert.Equal(IzzyMood.Idle, IzzyPetEngine.EvaluateMood(
            new IzzyInputContext(false, false, false, false, IsFocusTimerActive: false, IdleSeconds: 5)));
    }

    [Fact]
    public void IzzyPetEngine_ClampsEyeTrackingAndClosesEyesWhenSleeping()
    {
        var (ox, oy) = IzzyPetEngine.ComputeEyeOffset(500, 0, maxOffset: 1.6);
        Assert.Equal(1.6, ox);
        Assert.Equal(0.0, oy);

        var (zeroX, zeroY) = IzzyPetEngine.ComputeEyeOffset(0.2, 0.2);
        Assert.Equal(0.0, zeroX);
        Assert.Equal(0.0, zeroY);

        var sleepFrame = IzzyPetEngine.BuildFrame(
            new IzzyInputContext(false, false, false, false, IsFocusTimerActive: true, IdleSeconds: 10, CursorDeltaX: 300, CursorDeltaY: 100, TickMs: 1000));
        Assert.Equal(IzzyMood.Sleeping, sleepFrame.Mood);
        Assert.True(sleepFrame.EyesClosed);
        Assert.Equal(0.0, sleepFrame.EyeOffsetX);

        Assert.Contains("Izzy", IzzyPetEngine.PickPurrMessage(0));
        Assert.Contains("Izzy", IzzyPetEngine.PickPurrMessage(3));
    }

    [Fact]
    public void GoogleDesktopLensService_BuildsCandidatePathsAndDetectsCustomExe()
    {
        var candidates = GoogleDesktopLensService.BuildCandidateInstallPaths(@"C:\Users\Test\AppData\Local", @"C:\Program Files");
        Assert.True(candidates.Count >= 5);
        Assert.Contains(candidates, p => p.EndsWith("GoogleApp.exe", StringComparison.OrdinalIgnoreCase));

        string tempDir = Path.Combine(Path.GetTempPath(), "nectar_wave28_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeExe = Path.Combine(tempDir, "GoogleApp.exe");
            File.WriteAllBytes(fakeExe, [0x4D, 0x5A]);
            Assert.Equal(fakeExe, GoogleDesktopLensService.FindInstalledGoogleDesktopApp(fakeExe));
            Assert.Null(GoogleDesktopLensService.FindInstalledGoogleDesktopApp(Path.Combine(tempDir, "missing.exe")));
        }
        finally { Directory.Delete(tempDir, recursive: true); }
    }
}
