using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Nectar.WinUI.Interop;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;
using WinRT.Interop;
using W=Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Windows;

public sealed partial class SettingsWindow
{
    private CancellationTokenSource? _session;
    private void CopySession_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            var data=new DataPackage();
            data.SetText(SessionReport.Text);
            Clipboard.SetContent(data);
            DiagnosticsExportStatusText.Text="Copied session summary.";
        }
        catch{DiagnosticsExportStatusText.Text="Clipboard busy. Select the text to copy it.";}
    }

    private async Task<string> CheckMotion(CancellationToken token)
    {
        if(DisplayMotionHelper.IsReducedMotionEnabled())return "Reduced motion · skipped";
        var visual=ElementCompositionPreview.GetElementVisual(SessionProgress);
        var anim=visual.Compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(0f,.45f);
        anim.InsertKeyFrame(1f,1f);
        anim.Duration=TimeSpan.FromMilliseconds(600);
        var watch=Stopwatch.StartNew();
        double previous=0,longest=0;
        int intervals=0;
        void Sample(object? sender,object args)
        {
            double t=watch.Elapsed.TotalMilliseconds;
            if(previous>0){longest=Math.Max(longest,t-previous);intervals++;}
            previous=t;
        }
        CompositionTarget.Rendering+=Sample;
        try
        {
            visual.StartAnimation("Opacity",anim);
            await Task.Delay(620,token);
        }
        finally
        {
            CompositionTarget.Rendering-=Sample;
            visual.StopAnimation("Opacity");
            visual.Opacity=1;
        }
        return intervals>0?$"UI callbacks · longest gap {longest:0.0} ms over {intervals} intervals":"No visible animation samples";
    }

    private static async Task<string> CheckRestore(CancellationToken token)
    {
        if(App.GamingMode.IsActive)return "Window check skipped during gaming or streaming";
        var probe=new Window{Title="Nectar window check",Content=new TextBlock{Text="Checking restore…"}};
        try
        {
            probe.AppWindow.IsShownInSwitchers=false;
            probe.AppWindow.Resize(new(220,96));
            var handle=WindowNative.GetWindowHandle(probe);
            W.ShowWindow(handle,W.SW_SHOWNOACTIVATE);
            await Task.Delay(120,token);
            W.ShowWindow(handle,7);
            await Task.Delay(160,token);
            bool minimized=W.IsIconic(handle);
            W.ShowWindow(handle,W.SW_SHOWNOACTIVATE);
            await Task.Delay(180,token);
            return minimized&&!W.IsIconic(handle)&&W.IsWindowVisible(handle)?"Test window restored":"Could not verify minimize and restore";
        }
        finally{probe.Close();}
    }

    private async void Session_Click(object sender,RoutedEventArgs e)
    {
        if(_session!=null){_session.Cancel();return;}
        using var source=new CancellationTokenSource();
        _session=source;
        var token=source.Token;
        int seconds=SessionLength.SelectedIndex switch {1=>1800,2=>7200,3=>28800,_=>30};
        SessionButton.Content="Stop";
        SessionLength.IsEnabled=false;
        SessionProgress.Value=2;
        SessionReport.Text="Checking rendering, a temporary window and NekoDrop…";
        try
        {
            var motion=await CheckMotion(token);
            var restore=await CheckRestore(token);
            string bridge;
            try
            {
                var result=await App.NekoDrop.RefreshSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(6),token);
                bridge=result.Connected?"connected":result.Installed?"unavailable":"not detected";
            }
            catch(Exception) when(!token.IsCancellationRequested){bridge="check unavailable";}
            token.ThrowIfCancellationRequested();
            var start=App.Diagnostics.CaptureSnapshot();
            var clock=Stopwatch.StartNew();
            using var proc=Process.GetCurrentProcess();
            var cpu=proc.TotalProcessorTime;
            int n=0;
            while(clock.Elapsed.TotalSeconds<seconds)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(seconds==30?2:15,Math.Max(.1,seconds-clock.Elapsed.TotalSeconds))),token);
                proc.Refresh();
                var elapsed=clock.Elapsed;
                double avg=100*(proc.TotalProcessorTime-cpu).TotalMilliseconds/(elapsed.TotalMilliseconds*Environment.ProcessorCount);
                double mb=proc.PrivateMemorySize64/1048576d;
                SessionProgress.Value=Math.Min(100,100*elapsed.TotalSeconds/seconds);
                SessionReport.Text=$"{elapsed:hh\\:mm\\:ss} · {++n} samples · Nectar CPU {avg:0.00}% average\n"+
                    $"Private {mb:0.0} MB ({mb-start.PrivateMemoryMb:+0.0;-0.0;0.0}) · Handles {proc.HandleCount} ({proc.HandleCount-start.HandleCount:+0;-0;0})\n"+
                    $"{start.DisplayRefreshHz:0.#} Hz · {start.FrameBudgetMs:0.0} ms budget · {motion}\n"+
                    $"{restore} · Explorer taskbar {(W.FindWindowW("Shell_TrayWnd",null)!=0?"present":"missing")}\n"+
                    $"NekoDrop at start · {bridge} · BlueBubbles {(App.BlueBubbles.IsConfigured?"configured":"off")} · Weather {(App.Weather.Current.IsLoaded?"loaded":"unavailable")}";
            }
            SessionProgress.Value=100;
            SessionReport.Text="Finished · "+SessionReport.Text;
            RefreshDiagnosticsUi();
        }
        catch(OperationCanceledException){SessionReport.Text="Stopped · "+SessionReport.Text;}
        catch(Exception){SessionReport.Text="Could not complete the checks. Try again with Settings visible.";}
        finally{_session=null;SessionButton.Content="Start checks";SessionLength.IsEnabled=true;}
    }
}
