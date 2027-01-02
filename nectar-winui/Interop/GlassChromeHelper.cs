using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Services;
using Windows.Foundation;
using Windows.UI;

namespace Nectar.WinUI.Interop;

/// <summary>
/// Apple Liquid Glass / Tahoe optical layering helper:
/// - Directional top-lit specular rim gradient (Dark & Light calibrated)
/// - 1px inner top-edge glass thickness highlight brush
/// - Soft GPU CompositionDropShadow (automatically disabled in GamingMode)
/// - Pointer-reactive CompositionRadialGradientBrush sheen (zero CPU work when idle)
/// - Concentric corner-radius calculation
/// </summary>
internal static class GlassChromeHelper
{
    public static double ConcentricRadius(double outerRadius, double padding, double minRadius = 4.0)
        => MotionMath.ConcentricRadius(outerRadius, padding, minRadius);

    public static CornerRadius ConcentricCornerRadius(double outerRadius, double padding, double minRadius = 4.0)
        => new(ConcentricRadius(outerRadius, padding, minRadius));

    public static LinearGradientBrush CreateSpecularRimBrush(bool isLightTheme)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };

        if (isLightTheme)
        {
            brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), Offset = 0.0 });
            brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF), Offset = 0.34 });
            brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x1E, 0x0F, 0x17, 0x2A), Offset = 0.72 });
            brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x34, 0x0F, 0x17, 0x2A), Offset = 1.0 });
        }
        else
        {
            brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x6B, 0xFF, 0xFF, 0xFF), Offset = 0.0 });
            brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF), Offset = 0.28 });
            brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF), Offset = 0.65 });
            brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF), Offset = 1.0 });
        }

        return brush;
    }

    public static LinearGradientBrush CreateInnerTopSheenBrush(bool isLightTheme)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };

        byte edgeA = isLightTheme ? (byte)0x26 : (byte)0x08;
        byte midA = isLightTheme ? (byte)0x99 : (byte)0x48;
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(edgeA, 0xFF, 0xFF, 0xFF), Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(midA, 0xFF, 0xFF, 0xFF), Offset = 0.5 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(edgeA, 0xFF, 0xFF, 0xFF), Offset = 1.0 });
        return brush;
    }

    public static GlassChromeAttachment Attach(
        Border? chromeBorder,
        FrameworkElement? pointerHost = null,
        FrameworkElement? sheenOverlayHost = null,
        FrameworkElement? shadowHost = null,
        bool isLightTheme = false,
        bool lightweightMode = false,
        float shadowBlurRadius = 26f,
        float shadowOpacity = 0.40f,
        float shadowOffsetY = 8f)
    {
        return new GlassChromeAttachment(
            chromeBorder,
            pointerHost,
            sheenOverlayHost,
            shadowHost,
            isLightTheme,
            lightweightMode,
            shadowBlurRadius,
            shadowOpacity,
            shadowOffsetY);
    }
}

internal sealed class GlassChromeAttachment : IDisposable
{
    private readonly Border? _chromeBorder;
    private readonly FrameworkElement? _pointerHost;
    private readonly FrameworkElement? _sheenOverlayHost;
    private readonly FrameworkElement? _shadowHost;
    private readonly float _shadowBlurRadius;
    private readonly float _shadowOpacity;
    private readonly float _shadowOffsetY;

    private SpriteVisual? _sheenVisual;
    private CompositionRadialGradientBrush? _sheenBrush;
    private SpriteVisual? _shadowVisual;
    private DropShadow? _dropShadow;

    private bool _isLightTheme;
    private bool _lightweightMode;
    private bool _sheenVisible;
    private bool _disposed;

    public GlassChromeAttachment(
        Border? chromeBorder,
        FrameworkElement? pointerHost,
        FrameworkElement? sheenOverlayHost,
        FrameworkElement? shadowHost,
        bool isLightTheme,
        bool lightweightMode,
        float shadowBlurRadius,
        float shadowOpacity,
        float shadowOffsetY)
    {
        _chromeBorder = chromeBorder;
        _pointerHost = pointerHost;
        _sheenOverlayHost = sheenOverlayHost;
        _shadowHost = shadowHost;
        _isLightTheme = isLightTheme;
        _lightweightMode = lightweightMode;
        _shadowBlurRadius = shadowBlurRadius;
        _shadowOpacity = shadowOpacity;
        _shadowOffsetY = shadowOffsetY;

        ApplyRim();
        SetupSheenVisual();
        SetupShadowVisual();

        if (_pointerHost is not null && _sheenOverlayHost is not null)
        {
            _pointerHost.PointerMoved += OnPointerMoved;
            _pointerHost.PointerExited += OnPointerExited;
        }
    }

    public void UpdateState(bool isLightTheme, bool lightweightMode)
    {
        if (_disposed) return;
        _isLightTheme = isLightTheme;
        _lightweightMode = lightweightMode;

        ApplyRim();
        UpdateSheenBrushColors();
        UpdateShadowState();
    }

    private void ApplyRim()
    {
        if (_chromeBorder is null) return;
        try
        {
            _chromeBorder.BorderBrush = GlassChromeHelper.CreateSpecularRimBrush(_isLightTheme);
        }
        catch { }
    }

    private void SetupSheenVisual()
    {
        if (_sheenOverlayHost is null) return;
        try
        {
            _sheenOverlayHost.IsHitTestVisible = false;
            var hostVisual = ElementCompositionPreview.GetElementVisual(_sheenOverlayHost);
            var compositor = hostVisual.Compositor;

            _sheenBrush = compositor.CreateRadialGradientBrush();
            _sheenBrush.MappingMode = CompositionMappingMode.Relative;
            _sheenBrush.EllipseCenter = new Vector2(0.5f, 0.15f);
            _sheenBrush.EllipseRadius = new Vector2(0.42f, 0.42f);
            UpdateSheenBrushColors();

            _sheenVisual = compositor.CreateSpriteVisual();
            _sheenVisual.Brush = _sheenBrush;
            _sheenVisual.Opacity = 0f;
            _sheenVisual.Size = new Vector2(
                (float)Math.Max(1.0, _sheenOverlayHost.ActualWidth),
                (float)Math.Max(1.0, _sheenOverlayHost.ActualHeight));

            ElementCompositionPreview.SetElementChildVisual(_sheenOverlayHost, _sheenVisual);
            _sheenOverlayHost.SizeChanged += OnSheenHostSizeChanged;
        }
        catch { }
    }

    private void UpdateSheenBrushColors()
    {
        if (_sheenBrush is null || _sheenVisual is null) return;
        try
        {
            var compositor = _sheenVisual.Compositor;
            _sheenBrush.ColorStops.Clear();
            byte peakA = _isLightTheme ? (byte)0x38 : (byte)0x26;
            byte midA = _isLightTheme ? (byte)0x14 : (byte)0x0D;
            _sheenBrush.ColorStops.Add(compositor.CreateColorGradientStop(0.0f, Color.FromArgb(peakA, 0xFF, 0xFF, 0xFF)));
            _sheenBrush.ColorStops.Add(compositor.CreateColorGradientStop(0.55f, Color.FromArgb(midA, 0xFF, 0xFF, 0xFF)));
            _sheenBrush.ColorStops.Add(compositor.CreateColorGradientStop(1.0f, Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF)));

            if (_lightweightMode)
            {
                _sheenVisible = false;
                _sheenVisual.StopAnimation("Opacity");
                _sheenVisual.Opacity = 0f;
            }
        }
        catch { }
    }

    private void SetupShadowVisual()
    {
        if (_shadowHost is null) return;
        try
        {
            _shadowHost.IsHitTestVisible = false;
            var hostVisual = ElementCompositionPreview.GetElementVisual(_shadowHost);
            var compositor = hostVisual.Compositor;

            _dropShadow = compositor.CreateDropShadow();
            _dropShadow.BlurRadius = _shadowBlurRadius;
            _dropShadow.Color = Color.FromArgb(0xFF, 0x00, 0x00, 0x00);
            _dropShadow.Offset = new Vector3(0f, _shadowOffsetY, 0f);
            _dropShadow.Opacity = _lightweightMode ? 0f : _shadowOpacity;

            _shadowVisual = compositor.CreateSpriteVisual();
            _shadowVisual.Shadow = _dropShadow;
            _shadowVisual.Size = new Vector2(
                (float)Math.Max(1.0, _shadowHost.ActualWidth),
                (float)Math.Max(1.0, _shadowHost.ActualHeight));

            ElementCompositionPreview.SetElementChildVisual(_shadowHost, _shadowVisual);
            _shadowHost.SizeChanged += OnShadowHostSizeChanged;
        }
        catch { }
    }

    private void UpdateShadowState()
    {
        if (_dropShadow is null) return;
        try
        {
            _dropShadow.Opacity = _lightweightMode ? 0f : (_isLightTheme ? _shadowOpacity * 0.65f : _shadowOpacity);
        }
        catch { }
    }

    private void OnSheenHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_sheenVisual is not null && e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            _sheenVisual.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
        }
    }

    private void OnShadowHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_shadowVisual is not null && e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            _shadowVisual.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _lightweightMode || _sheenVisual is null || _sheenBrush is null || _pointerHost is null)
        {
            return;
        }

        double w = _pointerHost.ActualWidth;
        double h = _pointerHost.ActualHeight;
        if (w <= 1.0 || h <= 1.0) return;

        var pt = e.GetCurrentPoint(_pointerHost).Position;
        float nx = (float)Math.Clamp(pt.X / w, 0.0, 1.0);
        float ny = (float)Math.Clamp(pt.Y / h, 0.0, 1.0);
        _sheenBrush.EllipseCenter = new Vector2(nx, ny);

        if (!_sheenVisible)
        {
            _sheenVisible = true;
            FadeSheen(1f);
        }
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || !_sheenVisible) return;
        _sheenVisible = false;
        FadeSheen(0f);
    }

    private void FadeSheen(float targetOpacity)
    {
        if (_sheenVisual is null) return;
        try
        {
            var duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(160));
            if (duration <= TimeSpan.Zero)
            {
                _sheenVisual.StopAnimation("Opacity");
                _sheenVisual.Opacity = targetOpacity;
                return;
            }

            var compositor = _sheenVisual.Compositor;
            var anim = compositor.CreateScalarKeyFrameAnimation();
            anim.Duration = duration;
            anim.InsertKeyFrame(1f, targetOpacity);
            _sheenVisual.StartAnimation("Opacity", anim);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_pointerHost is not null)
        {
            _pointerHost.PointerMoved -= OnPointerMoved;
            _pointerHost.PointerExited -= OnPointerExited;
        }
        if (_sheenOverlayHost is not null)
        {
            _sheenOverlayHost.SizeChanged -= OnSheenHostSizeChanged;
            try { ElementCompositionPreview.SetElementChildVisual(_sheenOverlayHost, null); } catch { }
        }
        if (_shadowHost is not null)
        {
            _shadowHost.SizeChanged -= OnShadowHostSizeChanged;
            try { ElementCompositionPreview.SetElementChildVisual(_shadowHost, null); } catch { }
        }

        _sheenBrush?.Dispose();
        _sheenVisual?.Dispose();
        _dropShadow?.Dispose();
        _shadowVisual?.Dispose();
    }
}
