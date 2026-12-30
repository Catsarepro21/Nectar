namespace Nectar.WinUI.Services;

internal readonly record struct PaletteBounds(int X, int Y, int Width, int Height);

internal static class PalettePlacement
{
    public static PaletteBounds Fit(int left, int top, int right, int bottom, int desiredWidth,
        int desiredHeight, int preferredBottom, int margin)
    {
        int workWidth = Math.Max(1, right - left), workHeight = Math.Max(1, bottom - top);
        int mx = Math.Clamp(margin, 0, (workWidth - 1) / 2);
        int my = Math.Clamp(margin, 0, (workHeight - 1) / 2);
        int width = Math.Clamp(desiredWidth, 1, workWidth - 2 * mx);
        int lowest = bottom - my;
        int anchor = Math.Clamp(preferredBottom, top + my + 1, lowest);
        // Prefer room for the search bar. Move the anchor down if the dock occupies too much space.
        if (anchor - top - my < Math.Min(desiredHeight, workHeight - 2 * my)) anchor = lowest;
        int height = Math.Clamp(desiredHeight, 1, anchor - top - my);
        return new(left + (workWidth - width) / 2, anchor - height, width, height);
    }
}
