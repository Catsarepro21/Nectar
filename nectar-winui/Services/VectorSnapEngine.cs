namespace Nectar.WinUI.Services;

public enum VectorSnapDirection
{
    Center = 0,
    Right = 1,
    BottomRight = 2,
    Bottom = 3,
    BottomLeft = 4,
    Left = 5,
    TopLeft = 6,
    Top = 7,
    TopRight = 8
}

/// <summary>
/// Pure 8-way radial Vector Snap-Lens engine (Loop-inspired spatial tiling halo).
/// Resolves cursor displacement vectors into 8 compass sectors + center deadzone
/// and cycles horizontal split ratios (50% -> 66% -> 33%) on repeated taps.
/// </summary>
public static class VectorSnapEngine
{
    public const double DefaultDeadzonePx = 28.0;

    public static VectorSnapDirection ResolveDirection(double dx, double dy, double deadzonePx = DefaultDeadzonePx)
    {
        double dist = Math.Sqrt((dx * dx) + (dy * dy));
        if (dist < Math.Max(4.0, deadzonePx))
        {
            return VectorSnapDirection.Center;
        }

        // Screen coordinates: +X right, +Y down; atan2 returns [-pi, pi] where 0 is East (Right)
        double deg = Math.Atan2(dy, dx) * (180.0 / Math.PI);
        if (deg < 0) deg += 360.0;

        int sector = (int)Math.Floor(((deg + 22.5) % 360.0) / 45.0);
        return sector switch
        {
            0 => VectorSnapDirection.Right,
            1 => VectorSnapDirection.BottomRight,
            2 => VectorSnapDirection.Bottom,
            3 => VectorSnapDirection.BottomLeft,
            4 => VectorSnapDirection.Left,
            5 => VectorSnapDirection.TopLeft,
            6 => VectorSnapDirection.Top,
            7 => VectorSnapDirection.TopRight,
            _ => VectorSnapDirection.Center
        };
    }

    /// <summary>
    /// Maps a radial vector + repeat cycle index (0 = 50%, 1 = 66%, 2 = 33%) to a concrete SnapLayout.
    /// </summary>
    public static SnapLayout ResolveSnapLayout(VectorSnapDirection direction, int cycleIndex = 0)
    {
        int step = Math.Abs(cycleIndex) % 3;
        return direction switch
        {
            VectorSnapDirection.Left => step switch
            {
                0 => SnapLayout.LeftHalf,
                1 => SnapLayout.LeftTwoThirds,
                _ => SnapLayout.LeftThird
            },
            VectorSnapDirection.Right => step switch
            {
                0 => SnapLayout.RightHalf,
                1 => SnapLayout.RightTwoThirds,
                _ => SnapLayout.RightThird
            },
            VectorSnapDirection.Top => step == 0 ? SnapLayout.Maximize : SnapLayout.TopHalf,
            VectorSnapDirection.Bottom => SnapLayout.BottomHalf,
            VectorSnapDirection.TopLeft => SnapLayout.TopLeft,
            VectorSnapDirection.TopRight => SnapLayout.TopRight,
            VectorSnapDirection.BottomLeft => SnapLayout.BottomLeft,
            VectorSnapDirection.BottomRight => SnapLayout.BottomRight,
            VectorSnapDirection.Center => step == 0 ? SnapLayout.CenterLarge : SnapLayout.Center70,
            _ => SnapLayout.CenterLarge
        };
    }

    public static string GetDirectionLabel(VectorSnapDirection direction, int cycleIndex = 0)
    {
        var layout = ResolveSnapLayout(direction, cycleIndex);
        return layout switch
        {
            SnapLayout.LeftHalf => "Left 50%",
            SnapLayout.LeftTwoThirds => "Left 66%",
            SnapLayout.LeftThird => "Left 33%",
            SnapLayout.RightHalf => "Right 50%",
            SnapLayout.RightTwoThirds => "Right 66%",
            SnapLayout.RightThird => "Right 33%",
            SnapLayout.TopHalf => "Top Half",
            SnapLayout.BottomHalf => "Bottom Half",
            SnapLayout.TopLeft => "Top-Left Quarter",
            SnapLayout.TopRight => "Top-Right Quarter",
            SnapLayout.BottomLeft => "Bottom-Left Quarter",
            SnapLayout.BottomRight => "Bottom-Right Quarter",
            SnapLayout.Maximize => "Maximize",
            SnapLayout.CenterLarge => "Center 76%",
            SnapLayout.Center70 => "Center 70%",
            _ => "Snap"
        };
    }
}
