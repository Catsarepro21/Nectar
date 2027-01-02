using Microsoft.UI.Windowing;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class CaptureOverlayWindow : Window
{
    private readonly ScreenCaptureMode _mode;
    private readonly Action<string>? _onSnipSaved;
    private readonly Action<string>? _onCompletedMessage;
    private readonly IntPtr _hwnd;

    private double _scale = 1.0;
    private int _originScreenX;
    private int _originScreenY;
    private bool _dragging;
    private bool _isClosing;
    private global::Windows.Foundation.Point _startDip;
    private global::Windows.Foundation.Point _currentDip;

    public CaptureOverlayWindow(
        ScreenCaptureMode mode,
        Action<string>? onSnipSaved = null,
        Action<string>? onCompletedMessage = null)
    {
        _mode = mode;
        _onSnipSaved = onSnipSaved;
        _onCompletedMessage = onCompletedMessage;
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        ConfigureFullscreenOverlay();
    }

    private void ConfigureFullscreenOverlay()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        AppWindow.IsShownInSwitchers = false;
        Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: false);
        Win32InteropHelper.ExtendFrameForAcrylic(_hwnd);

        var (monitor, monitorScale) = Win32InteropHelper.GetMonitorAndScaleFromCursor();
        _originScreenX = monitor.rcMonitor.Left;
        _originScreenY = monitor.rcMonitor.Top;

        Win32InteropHelper.SetWindowPos(
            _hwnd,
            Win32InteropHelper.HWND_TOPMOST,
            monitor.rcMonitor.Left,
            monitor.rcMonitor.Top,
            monitor.rcMonitor.Width,
            monitor.rcMonitor.Height,
            Win32InteropHelper.SWP_SHOWWINDOW | Win32InteropHelper.SWP_FRAMECHANGED);

        _scale = Math.Max(1.0, monitorScale > 0 ? monitorScale : Win32InteropHelper.GetScaleFactor(_hwnd));

        if (_mode == ScreenCaptureMode.Eyedropper)
        {
            RootGrid.Background = new SolidColorBrush(Color.FromArgb(4, 0, 0, 0));
            HintText.Text = "Click any pixel to copy #HEX · Esc to cancel";
            ColorSwatch.Visibility = Visibility.Visible;
        }
        else if (_mode == ScreenCaptureMode.Ocr)
        {
            HintText.Text = "Drag over text to copy via OCR · Esc to cancel";
        }
        else if (_mode == ScreenCaptureMode.GoogleLens)
        {
            HintText.Text = "Drag to snip & search with Google Lens · Esc to cancel";
        }
        else if (_mode == ScreenCaptureMode.SmartLens)
        {
            HintText.Text = "Smart Lens: drag over any region for OCR + unit/currency/time/color · Esc to cancel";
        }
        else if (_mode == ScreenCaptureMode.SmartLensRedact)
        {
            HintText.Text = "Smart Lens Redact: drag over sensitive area to pixelate & copy · Esc to cancel";
        }
        else
        {
            HintText.Text = "Drag to snip · Hold Space to move · Esc to cancel";
        }

        RootGrid.Focus(FocusState.Programmatic);
    }

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == global::Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            SafeClose();
        }
    }

    private void RootGrid_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
    }

    private async void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(RootGrid);
        if (pt.Properties.IsRightButtonPressed)
        {
            SafeClose();
            return;
        }

        if (_isClosing) return;
        if (_mode == ScreenCaptureMode.Eyedropper)
        {
            try
            {
                int sx = _originScreenX + (int)Math.Round(pt.Position.X * _scale);
                int sy = _originScreenY + (int)Math.Round(pt.Position.Y * _scale);
                Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
                await Task.Delay(25);
                var col = ScreenCaptureService.SampleScreenPixel(sx, sy);
                string hex = $"#{col.R:X2}{col.G:X2}{col.B:X2}";
                CopyTextToClipboard(hex);
                _onCompletedMessage?.Invoke($"Copied {hex}");
            }
            catch (Exception ex)
            {
                Win32InteropHelper.Log($"CaptureOverlayWindow Eyedropper error: {ex.Message}");
            }
            finally
            {
                SafeClose();
            }
            return;
        }

        _dragging = true;
        _startDip = pt.Position;
        _currentDip = pt.Position;
        RootGrid.CapturePointer(e.Pointer);
        UpdateSelectionVisual();
    }

    private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(RootGrid).Position;

        if (_mode == ScreenCaptureMode.Eyedropper)
        {
            int sx = _originScreenX + (int)Math.Round(pt.X * _scale);
            int sy = _originScreenY + (int)Math.Round(pt.Y * _scale);
            var col = ScreenCaptureService.SampleScreenPixel(sx, sy);
            ColorSwatch.Background = new SolidColorBrush(col);
            CursorPillText.Text = $"#{col.R:X2}{col.G:X2}{col.B:X2}";
            CursorPill.Visibility = Visibility.Visible;
            double maxLeft = Math.Max(8, RootGrid.ActualWidth - 116);
            double maxTop = Math.Max(8, RootGrid.ActualHeight - 36);
            Canvas.SetLeft(CursorPill, Math.Clamp(pt.X + 16, 8, maxLeft));
            Canvas.SetTop(CursorPill, Math.Clamp(pt.Y - 32, 8, maxTop));
            return;
        }

        if (!_dragging) return;
        if((Win32InteropHelper.GetAsyncKeyState(0x20)&0x8000)!=0)
        {
            var horizontal=ConvenienceRules.Slide(_startDip.X,_currentDip.X,pt.X-_currentDip.X,RootGrid.ActualWidth);
            var vertical=ConvenienceRules.Slide(_startDip.Y,_currentDip.Y,pt.Y-_currentDip.Y,RootGrid.ActualHeight);
            _startDip=new(horizontal.start,vertical.start);
            _currentDip=new(horizontal.end,vertical.end);
        }
        else _currentDip = pt;
        UpdateSelectionVisual();
    }

    private async void RootGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        RootGrid.ReleasePointerCapture(e.Pointer);

        double x1 = Math.Min(_startDip.X, _currentDip.X);
        double y1 = Math.Min(_startDip.Y, _currentDip.Y);
        double wDip = Math.Abs(_currentDip.X - _startDip.X);
        double hDip = Math.Abs(_currentDip.Y - _startDip.Y);

        if (wDip < 8 || hDip < 8)
        {
            SafeClose();
            return;
        }

        int sx = _originScreenX + (int)Math.Round(x1 * _scale);
        int sy = _originScreenY + (int)Math.Round(y1 * _scale);
        int sw = (int)Math.Round(wDip * _scale);
        int sh = (int)Math.Round(hDip * _scale);

        // Hide overlay before BitBlt so the scrim isn't captured
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        await Task.Delay(35);

        try
        {
            if (_mode == ScreenCaptureMode.SnipToDrop)
            {
                string? pngPath = await ScreenCaptureService.SaveRegionPngAsync(sx, sy, sw, sh);
                if (!string.IsNullOrEmpty(pngPath))
                {
                    SnipCorner.Remember(sx,sy,sw,sh);
                    _onSnipSaved?.Invoke(pngPath);
                    _onCompletedMessage?.Invoke("Snip staged to Drop");
                }
            }
            else if (_mode == ScreenCaptureMode.Ocr)
            {
                string? text = await ScreenCaptureService.RecognizeRegionTextAsync(sx, sy, sw, sh);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    CopyTextToClipboard(text);
                    _onCompletedMessage?.Invoke($"Copied {text.Length} chars via OCR");
                }
                else
                {
                    _onCompletedMessage?.Invoke("No text detected in region");
                }
            }
            else if (_mode == ScreenCaptureMode.GoogleLens)
            {
                string? pngPath = await ScreenCaptureService.SaveRegionPngAsync(sx, sy, sw, sh);
                if (!string.IsNullOrEmpty(pngPath))
                {
                    try
                    {
                        var file = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(pngPath);
                        var pkg = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
                        pkg.SetBitmap(global::Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(file));
                        global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                    }
                    catch { }
                    GoogleDesktopLensService.OpenGoogleLensWeb();
                    _onCompletedMessage?.Invoke("Snip copied — press Ctrl+V in Google Lens");
                }
            }
            else if (_mode == ScreenCaptureMode.SmartLens)
            {
                byte[]? bgra = ScreenCaptureService.CaptureRegionBgra(sx, sy, sw, sh);
                if (bgra is not null)
                {
                    string? ocrText = await ScreenCaptureService.RecognizeBgraTextAsync(bgra, sw, sh);
                    var analysis = SmartLensEngine.Analyze(ocrText, bgra, sw, sh);
                    string copyText = analysis.PrimaryCopyText;
                    if (!string.IsNullOrWhiteSpace(copyText))
                    {
                        CopyTextToClipboard(copyText);
                    }
                    _onCompletedMessage?.Invoke($"Smart Lens · {analysis.BuildSummaryToast()}");
                }
                else
                {
                    _onCompletedMessage?.Invoke("Smart Lens · Could not capture region");
                }
            }
            else if (_mode == ScreenCaptureMode.SmartLensRedact)
            {
                byte[]? bgra = ScreenCaptureService.CaptureRegionBgra(sx, sy, sw, sh);
                if (bgra is not null)
                {
                    byte[] redacted = SmartLensEngine.PixelateBgra(bgra, sw, sh, blockSize: 12);
                    string? pngPath = await ScreenCaptureService.SaveBgraPngAsync(redacted, sw, sh, "redacted");
                    if (!string.IsNullOrEmpty(pngPath))
                    {
                        bool copied = false;
                        try
                        {
                            var file = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(pngPath);
                            var pkg = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
                            pkg.SetBitmap(global::Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(file));
                            global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                            global::Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                            copied = true;
                        }
                        catch { }
                        _onSnipSaved?.Invoke(pngPath);
                        _onCompletedMessage?.Invoke(copied
                            ? "Smart Lens · Redacted snip copied & staged to Drop"
                            : "Smart Lens · Redacted snip staged to Drop");
                    }
                }
                else
                {
                    _onCompletedMessage?.Invoke("Smart Lens · Could not capture region");
                }
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"CaptureOverlayWindow error: {ex.Message}");
        }
        finally
        {
            SafeClose();
        }
    }

    private void UpdateSelectionVisual()
    {
        double x = Math.Min(_startDip.X, _currentDip.X);
        double y = Math.Min(_startDip.Y, _currentDip.Y);
        double w = Math.Abs(_currentDip.X - _startDip.X);
        double h = Math.Abs(_currentDip.Y - _startDip.Y);

        SelectionRect.Visibility = Visibility.Visible;
        SelectionRect.Width = w;
        SelectionRect.Height = h;
        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);

        int pw = (int)Math.Round(w * _scale);
        int ph = (int)Math.Round(h * _scale);
        CursorPillText.Text = $"{pw} × {ph}";
        CursorPill.Visibility = Visibility.Visible;
        double maxLeft = Math.Max(8, RootGrid.ActualWidth - 116);
        double maxTop = Math.Max(8, RootGrid.ActualHeight - 36);
        Canvas.SetLeft(CursorPill, Math.Clamp(x + w + 8, 8, maxLeft));
        Canvas.SetTop(CursorPill, Math.Clamp(y, 8, maxTop));
    }

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Close(); } catch { }
    }

    private static void CopyTextToClipboard(string text)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
        }
        catch { }
    }
}
