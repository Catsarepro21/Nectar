namespace Nectar.WinUI.Services;

public static class SwitcherRelease
{
    // Low-level hooks run before GetAsyncKeyState reflects the event. Ignore the
    // physical key being released; only the opposite Alt key can keep it open.
    public static bool ShouldCommit(int releasedVk, bool leftAltDown, bool rightAltDown) =>
        releasedVk switch
        {
            0xA4 => !rightAltDown,
            0xA5 => !leftAltDown,
            0x12 => true,
            _ => false
        };
}
