using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;
using WinRT.Interop;
using W=Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Windows;

public sealed partial class SettingsWindow
{
#if CI_SMOKE || DEBUG
    internal Task<string> ExerciseMotionAsync() => CheckMotion(CancellationToken.None);

    internal void ExerciseSettingsPage(string page)
    {
        NavigateTo(page);
        SettingsScroll.UpdateLayout();
        var cards = SettingsCardsPanel.Children.OfType<Border>().Where(card => card.Visibility == Visibility.Visible).ToArray();
        if (cards.Length == 0 || cards.Any(card => !Equals(card.Tag, page)) ||
            PageTitle.Text != SettingsNavigation.Pages.Single(p => p.Id == page).Title)
            throw new InvalidOperationException("Invalid settings navigation: " + page);
        if (page == "connections" && cards.Any(card => IsFoldable(card) && Body(card).Visibility != Visibility.Collapsed))
            throw new InvalidOperationException("Connection forms should initially be collapsed");
    }

    internal void ExerciseSettingsSearch()
    {
        SettingsSearchBox.Text = "local source builder";
        FilterSettings();
        var cards = SettingsCardsPanel.Children.OfType<Border>().Where(card => card.Visibility == Visibility.Visible).ToArray();
        if (cards.Length != 1 || !Equals(cards[0].Tag, "updates") || Body(cards[0]).Visibility != Visibility.Visible)
            throw new InvalidOperationException("Source builder search did not expand the correct settings card");
        SettingsSearchBox.Text = "no-such-setting-9999";
        FilterSettings();
        if (NothingFound.Visibility != Visibility.Visible) throw new InvalidOperationException("Search empty state missing");
        SettingsSearchBox.Text = "";
        FilterSettings();
        if (NothingFound.Visibility == Visibility.Visible) throw new InvalidOperationException("Search did not restore selected page");
    }

    internal void ExerciseDashboard()
    {
        SettingsSearchBox.Text="quicklook";
        FilterSettings();
        var result = GestureResults.Children.OfType<Button>().Single(x => x.Visibility == Visibility.Visible);
        if (result.Tag is not 5 || GestureResults.Visibility != Visibility.Visible || NothingFound.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Quick Look search did not target the preview gesture");
        SettingsSearchBox.Text="Performance & diagnostics";
        FilterSettings();
        if(SettingsCardsPanel.Children.OfType<Border>().Count(x=>x.Visibility==Visibility.Visible)!=1 ||
            GestureResults.Visibility!=Visibility.Collapsed || SessionLength.Items.Count!=4 || _session!=null)throw new InvalidOperationException("Dashboard filter or idle state invalid");
    }
#endif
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
        // Sample dispatcher latency even on RDP and machines that disable animation.
        var delays = new List<double>();
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(15, token);
            var sent = Stopwatch.GetTimestamp();
            var done = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(() => done.TrySetResult(Stopwatch.GetElapsedTime(sent).TotalMilliseconds)))
                return "UI dispatcher unavailable";
            delays.Add(await done.Task.WaitAsync(token));
        }
        delays.Sort();
        string latency = $"UI queue p95 {delays[18]:0.00} ms (20 samples)";
        if (DisplayMotionHelper.IsReducedMotionEnabled()) return latency + " · fade skipped for reduced motion";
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
        return latency + (intervals > 0 ? $" · fade max gap {longest:0.0} ms over {intervals} intervals" : " · no visible animation samples");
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

    private static async Task<string> CheckBlueBubbles(CancellationToken token)
    {
        if(!App.BlueBubbles.IsConfigured)return "off";
        if(!Uri.TryCreate(App.BlueBubbles.ServerUrl,UriKind.Absolute,out var uri)||
            uri.Scheme is not ("https" or "http"))return "check server URL";
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var client=new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(uri.Host,uri.Port,limit.Token);
            return "server reachable (TCP only)";
        }
        catch(Exception) when(!token.IsCancellationRequested){return "server unreachable";}
    }

    // One optional per-process GPU sample, taken after the CPU measurement ends.
    private static string ReadGpuEngine()
    {
        try
        {
            string prefix = $"pid_{Environment.ProcessId}_";
            using var query = new System.Management.ManagementObjectSearcher(
                "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");
            query.Options.Timeout = TimeSpan.FromSeconds(3);
            using var results = query.Get();
            double? peak = null;
            foreach (System.Management.ManagementObject row in results)
            {
                using (row)
                {
                    if (row["Name"] is string name && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && row["UtilizationPercentage"] is object value)
                        peak = Math.Max(peak ?? 0, Convert.ToDouble(value));
                }
            }
            if (peak.HasValue) return $"Busiest Nectar GPU engine at finish: {peak.Value:0.#}%";
        }
        catch (Exception) { /* WDDM counters are optional. */ }
        return "Per-process GPU counters unavailable";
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
            var bubbles=await CheckBlueBubbles(token);
            token.ThrowIfCancellationRequested();
            var start=App.Diagnostics.CaptureSnapshot();
            var clock=Stopwatch.StartNew();
            using var proc=Process.GetCurrentProcess();
            var cpu=proc.TotalProcessorTime;
            double peakWorkingSet = start.WorkingSetMb;
            int n=0;
            while(clock.Elapsed.TotalSeconds<seconds)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(seconds==30?2:15,Math.Max(.1,seconds-clock.Elapsed.TotalSeconds))),token);
                proc.Refresh();
                peakWorkingSet = Math.Max(peakWorkingSet, proc.WorkingSet64 / 1048576d);
                var elapsed=clock.Elapsed;
                double avg=100*(proc.TotalProcessorTime-cpu).TotalMilliseconds/(elapsed.TotalMilliseconds*Environment.ProcessorCount);
                double mb=proc.PrivateMemorySize64/1048576d;
                SessionProgress.Value=Math.Min(100,100*elapsed.TotalSeconds/seconds);
                SessionReport.Text=$"{elapsed:hh\\:mm\\:ss} · {++n} samples · Nectar CPU {avg:0.00}% average\n"+
                    $"Peak working set {peakWorkingSet:0.0} MB · Private {mb:0.0} MB ({mb-start.PrivateMemoryMb:+0.0;-0.0;0.0}) · Handles {proc.HandleCount} ({proc.HandleCount-start.HandleCount:+0;-0;0})\n"+
                    $"{start.DisplayRefreshHz:0.#} Hz · {start.FrameBudgetMs:0.0} ms budget · {motion}\n"+
                    $"{restore} · Explorer taskbar {(W.FindWindowW("Shell_TrayWnd",null)!=0?"present":"missing")}\n"+
                    $"NekoDrop at start · {bridge} · BlueBubbles · {bubbles} · Weather {(App.Weather.Current.IsLoaded?"loaded":"unavailable")}";
            }
            SessionProgress.Value=100;
            string gpu;
            try { gpu = await Task.Run(ReadGpuEngine, token).WaitAsync(TimeSpan.FromSeconds(4), token); }
            catch (TimeoutException) { gpu = "GPU sample timed out"; }
            SessionReport.Text = "Finished · " + SessionReport.Text + "\n" + gpu;
            RefreshDiagnosticsUi();
        }
        catch(OperationCanceledException){SessionReport.Text=SessionProgress.Value<=2?"Checks stopped.":"Stopped · "+SessionReport.Text;}
        catch(Exception){SessionReport.Text="Could not complete the checks. Try again with Settings visible.";}
        finally{_session=null;SessionButton.Content="Start checks";SessionLength.IsEnabled=true;}
    }
}
