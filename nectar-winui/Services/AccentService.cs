using System.Globalization;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Windows.UI;

namespace Nectar.WinUI.Services;

public sealed record AccentPreset(string Name, string Hex, Color Color);

public sealed class AccentService
{
    public static readonly Color CobaltFallback = Color.FromArgb(255, 0x3B, 0x82, 0xF6);
    public static readonly Color FrostedSilverFallback = Color.FromArgb(255, 0xE6, 0xEE, 0xF8);

    public IReadOnlyList<AccentPreset> Presets { get; } =
    [
        new("Frosted Silver", "#E6EEF8", FrostedSilverFallback),
        new("Titanium", "#CBD5E1", Color.FromArgb(255, 0xCB, 0xD5, 0xE1)),
        new("Graphite", "#9CA3AF", Color.FromArgb(255, 0x9C, 0xA3, 0xAF)),
        new("Nectar Amber", "#F59E0B", Color.FromArgb(255, 0xF5, 0x9E, 0x0B)),
        new("Cobalt Blue", "#3B82F6", Color.FromArgb(255, 0x3B, 0x82, 0xF6)),
        new("Emerald", "#10B981", Color.FromArgb(255, 0x10, 0xB9, 0x81)),
    ];

    private bool _matchWindowsAccent = false;
    private Color _manualAccent = FrostedSilverFallback;
    private Color _currentAccent = FrostedSilverFallback;
    private readonly Dictionary<byte, SolidColorBrush> _brushCache = new();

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

    public SolidColorBrush CreateSolidBrush(byte alpha = 255) => GetCachedBrush(alpha);

    public SolidColorBrush CreateGlassTintBrush(byte alpha = 52) => GetCachedBrush(alpha);

    public SolidColorBrush CreateGlassBorderBrush(byte alpha = 128) => GetCachedBrush(alpha);

    private SolidColorBrush GetCachedBrush(byte alpha)
    {
        if (_brushCache.TryGetValue(alpha, out var cached))
        {
            return cached;
        }
        Color c = _currentAccent;
        var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        _brushCache[alpha] = brush;
        return brush;
    }

    private void SetCurrentAccent(Color color)
    {
        if (_currentAccent == color) return;
        _currentAccent = color;
        _brushCache.Clear();
        AccentChanged?.Invoke(this, _currentAccent);
    }
}
