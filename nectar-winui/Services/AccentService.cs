using System.Globalization;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Windows.UI;

namespace Nectar.WinUI.Services;

public sealed record AccentPreset(string Name, string Hex, Color Color);

public sealed class AccentService
{
    public static readonly Color CobaltFallback = Color.FromArgb(255, 0x3B, 0x82, 0xF6);

    public IReadOnlyList<AccentPreset> Presets { get; } =
    [
        new("Nectar Amber", "#F59E0B", Color.FromArgb(255, 0xF5, 0x9E, 0x0B)),
        new("Cobalt Blue", "#3B82F6", Color.FromArgb(255, 0x3B, 0x82, 0xF6)),
        new("Emerald", "#10B981", Color.FromArgb(255, 0x10, 0xB9, 0x81)),
        new("Violet", "#8B5CF6", Color.FromArgb(255, 0x8B, 0x5C, 0xF6)),
        new("Graphite", "#6B7280", Color.FromArgb(255, 0x6B, 0x72, 0x80)),
    ];

    private bool _matchWindowsAccent = true;
    private Color _manualAccent = CobaltFallback;
    private Color _currentAccent = CobaltFallback;

    public event EventHandler<Color>? AccentChanged;

    public bool MatchWindowsAccent
    {
        get => _matchWindowsAccent;
        set
        {
            if (_matchWindowsAccent == value) return;
            _matchWindowsAccent = value;
            if (_matchWindowsAccent)
            {
                RefreshFromWindows();
            }
            else
            {
                SetCurrentAccent(_manualAccent);
            }
        }
    }

    public Color CurrentAccent => _currentAccent;

    public string ManualAccentHex => $"#{_manualAccent.R:X2}{_manualAccent.G:X2}{_manualAccent.B:X2}";

    public bool TrySetManualAccentHex(string? hex, bool applyIfManual = true)
    {
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string clean = hex.Trim().TrimStart('#');
        if (clean.Length != 6) return false;
        if (!byte.TryParse(clean[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return false;
        }

        _manualAccent = Color.FromArgb(255, r, g, b);
        if (!_matchWindowsAccent && applyIfManual)
        {
            SetCurrentAccent(_manualAccent);
        }
        return true;
    }

    public void SelectPreset(AccentPreset preset)
    {
        _manualAccent = preset.Color;
        _matchWindowsAccent = false;
        SetCurrentAccent(preset.Color);
    }

    public Color ReadWindowsDwmAccent()
    {
        if (Win32InteropHelper.TryReadDwmAccentDword(out uint abgr))
        {
            // HKCU\Software\Microsoft\Windows\DWM\AccentColor is stored as 0xAABBGGRR
            byte r = (byte)(abgr & 0xFF);
            byte g = (byte)((abgr >> 8) & 0xFF);
            byte b = (byte)((abgr >> 16) & 0xFF);
            return Color.FromArgb(255, r, g, b);
        }
        return CobaltFallback;
    }

    public void RefreshFromWindows()
    {
        if (!_matchWindowsAccent) return;
        SetCurrentAccent(ReadWindowsDwmAccent());
    }

    public SolidColorBrush CreateSolidBrush(byte alpha = 255)
    {
        Color c = _currentAccent;
        return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
    }

    public SolidColorBrush CreateGlassTintBrush(byte alpha = 52)
    {
        Color c = _currentAccent;
        return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
    }

    public SolidColorBrush CreateGlassBorderBrush(byte alpha = 128)
    {
        Color c = _currentAccent;
        return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
    }

    private void SetCurrentAccent(Color color)
    {
        if (_currentAccent == color) return;
        _currentAccent = color;
        AccentChanged?.Invoke(this, _currentAccent);
    }
}
