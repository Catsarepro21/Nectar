namespace Nectar.WinUI.Services;

public enum IzzyMood
{
    Sleeping = 0,
    Idle = 1,
    WatchingCursor = 2,
    Working = 3,
    Alert = 4,
    GamingHidden = 5
}

public sealed record IzzyInputContext(
    bool IsGamingActive,
    bool HasPendingAlertOrApproval,
    bool IsAgentOrBuildRunning,
    bool IsDraggingOrHoveringNotch,
    bool IsFocusTimerActive,
    double IdleSeconds,
    double CursorDeltaX = 0,
    double CursorDeltaY = 0,
    long TickMs = 0);

public sealed record IzzyVisualFrame(
    IzzyMood Mood,
    string Tooltip,
    bool EyesClosed,
    double EyeOffsetX,
    double EyeOffsetY,
    double TailAngleDeg,
    double EarTwitchOffsetY);

/// <summary>
/// Pure-C# companion state machine for Izzy — Rehan's grey-and-white bicolor shorthair cat
/// (slate-grey cap/ears/back/tail, snowy-white muzzle/chest, pale yellow-green eyes, dark reflective collar).
/// </summary>
public static class IzzyPetEngine
{
    public const string CoatGreyHex = "#7D8591";
    public const string CoatDarkTailTipHex = "#525863";
    public const string CoatWhiteHex = "#F2F5FA";
    public const string EyeYellowGreenHex = "#C8D688";
    public const string CollarDarkHex = "#22262E";

    private static readonly string[] PurrMessages =
    [
        "Izzy purrs softly from the Notch",
        "Izzy kneads the obsidian glass",
        "Izzy slow-blinks at you",
        "Izzy flicks her tail and curls back up"
    ];

    public static IzzyMood EvaluateMood(IzzyInputContext ctx)
    {
        if (ctx.IsGamingActive) return IzzyMood.GamingHidden;
        if (ctx.HasPendingAlertOrApproval) return IzzyMood.Alert;
        if (ctx.IsAgentOrBuildRunning) return IzzyMood.Working;
        if (ctx.IsDraggingOrHoveringNotch) return IzzyMood.WatchingCursor;
        if (ctx.IsFocusTimerActive || ctx.IdleSeconds >= 45.0) return IzzyMood.Sleeping;
        return IzzyMood.Idle;
    }

    public static (double OffsetX, double OffsetY) ComputeEyeOffset(
        double cursorDeltaX,
        double cursorDeltaY,
        double maxOffset = 1.6)
    {
        double dist = Math.Sqrt(cursorDeltaX * cursorDeltaX + cursorDeltaY * cursorDeltaY);
        if (dist < 1.0) return (0.0, 0.0);

        double scale = Math.Min(1.0, dist / 240.0) * maxOffset;
        double ox = (cursorDeltaX / dist) * scale;
        double oy = (cursorDeltaY / dist) * scale;
        return (Math.Round(ox, 2), Math.Round(oy, 2));
    }

    public static IzzyVisualFrame BuildFrame(IzzyInputContext ctx)
    {
        var mood = EvaluateMood(ctx);
        double phaseSec = ctx.TickMs / 1000.0;

        // Periodic natural blink (~180 ms every 5.2 seconds) when Idle
        bool naturalBlink = mood == IzzyMood.Idle && (ctx.TickMs % 5200) < 180;
        bool eyesClosed = mood == IzzyMood.Sleeping || naturalBlink;

        var (ex, ey) = mood is IzzyMood.WatchingCursor or IzzyMood.Working or IzzyMood.Alert
            ? ComputeEyeOffset(ctx.CursorDeltaX, ctx.CursorDeltaY)
            : (0.0, 0.0);

        double tailAngle = mood switch
        {
            IzzyMood.Alert => Math.Sin(phaseSec * 9.0) * 18.0,
            IzzyMood.Working => Math.Sin(phaseSec * 5.0) * 11.0,
            IzzyMood.WatchingCursor => Math.Sin(phaseSec * 3.2) * 8.0,
            IzzyMood.Sleeping => Math.Sin(phaseSec * 0.6) * 2.5,
            _ => Math.Sin(phaseSec * 1.4) * 5.0
        };

        double earTwitch = mood == IzzyMood.Alert && ((ctx.TickMs / 350) % 2 == 0) ? -1.2 : 0.0;

        string tooltip = mood switch
        {
            IzzyMood.Alert => "Izzy · Agent or alert waiting",
            IzzyMood.Working => "Izzy · Watching active task",
            IzzyMood.WatchingCursor => "Izzy · Watching your cursor",
            IzzyMood.Sleeping => "Izzy · Napping on the Notch",
            IzzyMood.GamingHidden => "Izzy · Tucked away for Gaming Mode",
            _ => "Izzy · Click to pet"
        };

        return new IzzyVisualFrame(mood, tooltip, eyesClosed, ex, ey, Math.Round(tailAngle, 2), earTwitch);
    }

    public static string PickPurrMessage(int clickCount)
        => PurrMessages[Math.Abs(clickCount) % PurrMessages.Length];
}
