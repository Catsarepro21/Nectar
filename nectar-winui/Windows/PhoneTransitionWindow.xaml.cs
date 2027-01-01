using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT;
using WinRT.Interop;
using W = Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Windows;

/// <summary>A short-lived, non-activating DWM thumbnail destination. Never moves the real phone.</summary>
public sealed partial class PhoneTransitionWindow : Window
{
    private readonly IntPtr _hwnd;
    private IntPtr _thumbnail, _thumbnailSource;
    private DesktopAcrylicController? _acrylic;
    private bool _closed;
    private bool _shown;
    private byte _thumbnailOpacity;
    public PhoneRect CurrentRect { get; private set; }

    public PhoneTransitionWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.SetBorderAndTitleBar(false, false);
            p.IsResizable = p.IsMinimizable = p.IsMaximizable = false;
            p.IsAlwaysOnTop = true;
        }
        AppWindow.IsShownInSwitchers = false;
        W.ApplyBorderlessOverlayStyles(_hwnd, W.DWMWCP_ROUND, nonActivating: true);
        W.ExtendFrameForAcrylic(_hwnd);
        try
        {
            if (DesktopAcrylicController.IsSupported())
            {
                var config = new SystemBackdropConfiguration { IsInputActive = true, Theme = SystemBackdropTheme.Dark };
                _acrylic = new DesktopAcrylicController();
                DisplayMotionHelper.ApplyLiquidGlassMaterial(_acrylic, config, App.Settings.CurrentPreset, GlassSurfaceKind.Flyout);
                _acrylic.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
                _acrylic.SetSystemBackdropConfiguration(config);
            }
        }
        catch { _acrylic?.Dispose(); _acrylic = null; }
        Closed += (_, _) =>
        {
            _closed = true;
            Unregister();
            _acrylic?.Dispose();
            _acrylic = null;
        };
    }

    public void ShowAt(PhoneRect rect, bool connecting)
    {
        Place(rect);
        ConnectingContent.Visibility = connecting ? Visibility.Visible : Visibility.Collapsed;
        if (connecting)
        {
            var bezel = ElementCompositionPreview.GetElementVisual(TitaniumBezel);
            bezel.Opacity = 0;
            DisplayMotionHelper.AnimateElementOpacity(TitaniumBezel, 1, TimeSpan.FromMilliseconds(160));
            MotionKit.SpringContent(ConnectingContent, true, new Vector3(0, 0, 0), TimeSpan.FromMilliseconds(240), initialize: true);
            MotionKit.Sweep(ConnectingShimmer, true);
        }
        W.ShowWindow(_hwnd, W.SW_SHOWNOACTIVATE);
        _shown = true;
    }

    public bool BindThumbnail(IntPtr source, bool immediatelyVisible)
    {
        if (_thumbnail != IntPtr.Zero && _thumbnailSource == source) return true;
        Unregister();
        if (source == IntPtr.Zero || W.DwmRegisterThumbnail(_hwnd, source, out _thumbnail) != 0 || _thumbnail == IntPtr.Zero)
            return false;
        _thumbnailSource = source;
        _thumbnailOpacity = immediatelyVisible ? (byte)255 : (byte)0;
        return UpdateThumbnail();
    }

    private bool UpdateThumbnail()
    {
        if (_thumbnail == IntPtr.Zero) return false;
        var properties = new W.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = W.DWM_TNP_RECTDESTINATION | W.DWM_TNP_VISIBLE | W.DWM_TNP_OPACITY | W.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = new W.RECT { Left = 0, Top = 0, Right = CurrentRect.Width, Bottom = CurrentRect.Height },
            opacity = _thumbnailOpacity,
            fVisible = true,
            fSourceClientAreaOnly = false
        };
        return W.DwmUpdateThumbnailProperties(_thumbnail, ref properties) == 0;
    }

    // DWM thumbnails aren't XAML visuals: their destination must follow the temporary HWND.
    // Only this proxy is moved, for a bounded 240 ms. Never reposition the source per frame.
    public async Task GlideAsync(PhoneRect target, bool dismiss, CancellationToken token)
    {
        if (!_shown) ShowAt(target, connecting: !dismiss);
        PhoneRect start = CurrentRect;
        var clock = Stopwatch.StartNew();
        int startOpacity = _thumbnailOpacity;
        bool reducedMotion = DisplayMotionHelper.IsReducedMotionEnabled();
        if (_thumbnail == IntPtr.Zero)
        {
            ConnectingContent.Visibility = Visibility.Visible;
            MotionKit.SpringContent(ConnectingContent, !dismiss, new Vector3((float)(ConnectingContent.ActualWidth / 2),
                dismiss ? 0 : (float)(ConnectingContent.ActualHeight / 2), 0), TimeSpan.FromMilliseconds(240));
            MotionKit.Sweep(ConnectingShimmer, !dismiss);
        }
        DisplayMotionHelper.BeginCompositorClockBoost();
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_closed) throw new OperationCanceledException(token);
                bool instant = !PhoneHandoffMath.UseProxy(reducedMotion, App.GamingMode.IsActive);
                double t = instant ? 1 : Math.Min(1, clock.Elapsed.TotalMilliseconds / PhoneHandoffMath.DurationMs);
                Place(PhoneHandoffMath.Interpolate(start, target, PhoneHandoffMath.Progress(t, dismiss)));
                if (dismiss && _thumbnail != IntPtr.Zero && t >= .70)
                {
                    _thumbnailOpacity = (byte)Math.Round(startOpacity * Math.Clamp((1 - t) / .30, 0, 1));
                    if (!UpdateThumbnail()) throw new InvalidOperationException("DWM thumbnail unavailable");
                }
                if (t >= 1) break;
                await Task.Delay(16, token);
            }
        }
        finally { DisplayMotionHelper.EndCompositorClockBoost(); }
    }

    public async Task RevealThumbnailAsync(CancellationToken token)
    {
        MotionKit.Sweep(ConnectingShimmer, false);
        DisplayMotionHelper.AnimateElementOpacity(ConnectingContent, 0, TimeSpan.FromMilliseconds(115));
        var clock = Stopwatch.StartNew();
        int start = _thumbnailOpacity;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            double t = !PhoneHandoffMath.UseProxy(DisplayMotionHelper.IsReducedMotionEnabled(), App.GamingMode.IsActive)
                ? 1 : Math.Min(1, clock.Elapsed.TotalMilliseconds / 115);
            _thumbnailOpacity = (byte)Math.Round(start + (255 - start) * t);
            if (!UpdateThumbnail()) throw new InvalidOperationException("DWM thumbnail unavailable");
            if (t >= 1) break;
            await Task.Delay(16, token);
        }
        ConnectingContent.Visibility = Visibility.Collapsed;
    }

    private void Place(PhoneRect rect)
    {
        if (!rect.Valid || _closed) return;
        if (rect != CurrentRect)
        {
            CurrentRect = rect;
            if (!W.SetWindowPos(_hwnd, W.HWND_TOPMOST, rect.Left, rect.Top, rect.Width, rect.Height, W.SWP_NOACTIVATE))
                throw new InvalidOperationException("Could not position phone proxy");
            if (_thumbnail != IntPtr.Zero && !UpdateThumbnail())
                throw new InvalidOperationException("Could not reposition phone thumbnail");
        }
    }

    private void Unregister()
    {
        if (_thumbnail == IntPtr.Zero) return;
        W.DwmUnregisterThumbnail(_thumbnail);
        _thumbnail = _thumbnailSource = IntPtr.Zero;
    }

    public void TearDown()
    {
        if (_closed) return;
        try { MotionKit.Sweep(ConnectingShimmer, false); } catch { }
        try { Unregister(); } finally { W.ShowWindow(_hwnd, W.SW_HIDE); Close(); }
    }
}
