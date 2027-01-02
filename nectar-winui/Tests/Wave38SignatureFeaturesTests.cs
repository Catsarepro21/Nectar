using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class Wave38SignatureFeaturesTests
{
    [Fact]
    public void ShakeShelfEngine_TriggersOnThreeRapidDragReversalsAndRespectsCooldown()
    {
        var engine = new ShakeShelfEngine(requiredReversals: 3, windowMs: 380, minExcursionPx: 24, cooldownMs: 1400);

        Assert.False(engine.RecordSample(100, 100, 0, leftButtonDown: true));
        Assert.False(engine.RecordSample(140, 100, 40, leftButtonDown: true));  // right
        Assert.False(engine.RecordSample(100, 100, 90, leftButtonDown: true));  // rev 1 (left)
        Assert.False(engine.RecordSample(145, 100, 140, leftButtonDown: true)); // rev 2 (right)
        Assert.True(engine.RecordSample(100, 100, 190, leftButtonDown: true));  // rev 3 (left) -> TRIGGER

        // Immediately shaking again inside cooldown must not trigger
        Assert.False(engine.RecordSample(145, 100, 240, leftButtonDown: true));
        Assert.False(engine.RecordSample(100, 100, 290, leftButtonDown: true));
        Assert.False(engine.RecordSample(145, 100, 340, leftButtonDown: true));
        Assert.False(engine.RecordSample(100, 100, 390, leftButtonDown: true));
    }

    [Fact]
    public void ShakeShelfEngine_IgnoresNonDragAndSlowMovement()
    {
        var engine = new ShakeShelfEngine();
        Assert.False(engine.RecordSample(100, 100, 0, leftButtonDown: false));
        Assert.False(engine.RecordSample(200, 100, 30, leftButtonDown: false));
        Assert.False(engine.RecordSample(100, 100, 60, leftButtonDown: false));
        Assert.False(engine.RecordSample(200, 100, 90, leftButtonDown: false));
        Assert.False(engine.RecordSample(100, 100, 120, leftButtonDown: false));
    }

    [Fact]
    public void VectorSnapEngine_ResolvesEightWayAnglesAndCyclesHorizontalRatios()
    {
        Assert.Equal(VectorSnapDirection.Center, VectorSnapEngine.ResolveDirection(5, 5));
        Assert.Equal(VectorSnapDirection.Right, VectorSnapEngine.ResolveDirection(60, 0));
        Assert.Equal(VectorSnapDirection.Left, VectorSnapEngine.ResolveDirection(-60, 0));
        Assert.Equal(VectorSnapDirection.Top, VectorSnapEngine.ResolveDirection(0, -60));
        Assert.Equal(VectorSnapDirection.Bottom, VectorSnapEngine.ResolveDirection(0, 60));
        Assert.Equal(VectorSnapDirection.TopRight, VectorSnapEngine.ResolveDirection(50, -50));
        Assert.Equal(VectorSnapDirection.BottomLeft, VectorSnapEngine.ResolveDirection(-50, 50));

        // 50% -> 66% -> 33% cycling on repeated Left snaps
        Assert.Equal(SnapLayout.LeftHalf, VectorSnapEngine.ResolveSnapLayout(VectorSnapDirection.Left, 0));
        Assert.Equal(SnapLayout.LeftTwoThirds, VectorSnapEngine.ResolveSnapLayout(VectorSnapDirection.Left, 1));
        Assert.Equal(SnapLayout.LeftThird, VectorSnapEngine.ResolveSnapLayout(VectorSnapDirection.Left, 2));
        Assert.Equal(SnapLayout.LeftHalf, VectorSnapEngine.ResolveSnapLayout(VectorSnapDirection.Left, 3));
        Assert.Equal("Left 66%", VectorSnapEngine.GetDirectionLabel(VectorSnapDirection.Left, 1));
    }

    [Fact]
    public void FocusDimmerEngine_ClampsIntensityAndBypassesSystemClasses()
    {
        Assert.Equal(FocusDimmerEngine.MinIntensity, FocusDimmerEngine.ClampIntensity(-0.5));
        Assert.Equal(FocusDimmerEngine.MaxIntensity, FocusDimmerEngine.ClampIntensity(1.5));
        Assert.InRange(FocusDimmerEngine.ToAlphaByte(0.5), 120, 135);

        Assert.True(FocusDimmerEngine.ShouldBypassWindowClass("Shell_TrayWnd"));
        Assert.True(FocusDimmerEngine.ShouldBypassWindowClass("NectarFocusDimmerClass"));
        Assert.False(FocusDimmerEngine.ShouldBypassWindowClass("Chrome_WidgetWin_1"));
    }

    [Fact]
    public void UsbDeviceService_DiffDrives_DetectsArrivalsAndRemovals()
    {
        var prev = new Dictionary<string, UsbDriveSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            ["E:"] = new UsbDriveSnapshot("E:", "SanDisk", 64L * 1024 * 1024 * 1024, 32L * 1024 * 1024 * 1024)
        };
        var curr = new Dictionary<string, UsbDriveSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            ["F:"] = new UsbDriveSnapshot("F:", "BackupSSD", 512L * 1024 * 1024 * 1024, 256L * 1024 * 1024 * 1024)
        };

        var diff = UsbDeviceService.DiffDrives(prev, curr);
        Assert.Single(diff.Arrived);
        Assert.Equal("BackupSSD (F:)", diff.Arrived[0].DisplayTitle);
        Assert.Single(diff.Removed);
        Assert.Equal("SanDisk (E:)", diff.Removed[0].DisplayTitle);
    }

    [Fact]
    public void DictationAudioMath_BuildsValidWavHeaderAndNormalizedRms()
    {
        byte[] silence = new byte[320];
        Assert.Equal(0.0, DictationAudioMath.ComputeNormalizedRms(silence));

        byte[] loud = new byte[320];
        for (int i = 0; i < 160; i++)
        {
            short sample = (short)(i % 2 == 0 ? 12000 : -12000);
            loud[i * 2] = (byte)(sample & 0xFF);
            loud[(i * 2) + 1] = (byte)((sample >> 8) & 0xFF);
        }
        double rms = DictationAudioMath.ComputeNormalizedRms(loud);
        Assert.InRange(rms, 0.5, 1.0);

        byte[] wav = DictationAudioMath.BuildWavBytes(loud);
        Assert.Equal(44 + loud.Length, wav.Length);
        Assert.Equal((byte)'R', wav[0]);
        Assert.Equal((byte)'I', wav[1]);
        Assert.Equal((byte)'F', wav[2]);
        Assert.Equal((byte)'F', wav[3]);
        Assert.Equal((byte)'W', wav[8]);
        Assert.Equal((byte)'A', wav[9]);
        Assert.Equal((byte)'V', wav[10]);
        Assert.Equal((byte)'E', wav[11]);
    }
}
