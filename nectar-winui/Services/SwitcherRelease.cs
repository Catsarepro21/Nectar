namespace Nectar.WinUI.Services;

public static class SwitcherRelease
{
    public const int VkTab = 0x09;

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

/// <summary>
/// Pure key-pair swallow state machine for Orbit Alt+Tab interception.
/// Guarantees that both VK_TAB key-down AND VK_TAB key-up are swallowed while
/// the switcher is visible (or whenever the matching key-down was swallowed)
/// so stray Tab key-ups never leak to Windows' stock switcher or foreground apps.
/// </summary>
public sealed class AltTabKeyPairState
{
    private volatile bool _tabDownSwallowed;

    public bool TabDownSwallowed => _tabDownSwallowed;

    public void Reset() => _tabDownSwallowed = false;

    public bool ShouldSwallowTab(
        bool isKeyDown,
        bool isKeyUp,
        bool altDown,
        bool ctrlDown,
        bool switcherVisible)
    {
        if (isKeyDown)
        {
            if ((altDown && !ctrlDown) || switcherVisible)
            {
                _tabDownSwallowed = true;
                return true;
            }
            return false;
        }

        if (isKeyUp)
        {
            if (switcherVisible || _tabDownSwallowed)
            {
                _tabDownSwallowed = false;
                return true;
            }
            return false;
        }

        return false;
    }
}
