using Microsoft.Win32;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using W=Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Services;

// Only remember deliberate changes from Nectar's mixer. Keep mute independent.
internal static class VolumeMemory
{
    private const string Key=@"Software\Nectar\Mixer";
    private static readonly ConcurrentDictionary<string,int> saved=new();
    private static readonly ConcurrentDictionary<uint,long> restored=new();
    private static readonly ConcurrentDictionary<string,CancellationTokenSource> writes=new();
    private static volatile bool active;
    private static string Id(string exe)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(exe.ToUpperInvariant())));
    internal static void Enable(bool enabled)
    {
        active=false;
        saved.Clear();
        restored.Clear();
        try
        {
            if(!enabled){Registry.CurrentUser.DeleteSubKeyTree(Key,false);return;}
            using var key=Registry.CurrentUser.OpenSubKey(Key);
            if(key!=null)foreach(var id in key.GetValueNames())
                if(key.GetValue(id) is int v && v>=0 && v<=100)saved[id]=v;
            active=true;
        }
        catch{}
    }

    internal static async void Remember(AudioSessionItem item,int level)
    {
        if(!active||string.IsNullOrEmpty(item.ExecutablePath))return;
        string id=Id(item.ExecutablePath);
        if(saved.TryGetValue(id,out var old)&&old==level)return;
        saved[id]=level;
        if(writes.TryRemove(id,out var pending))pending.Cancel();
        using var token=new CancellationTokenSource();
        writes[id]=token;
        try
        {
            await Task.Delay(450,token.Token);
            if(!active||token.IsCancellationRequested||!saved.TryGetValue(id,out int v)||v!=level)return;
            using var key=Registry.CurrentUser.CreateSubKey(Key);
            key.SetValue(id,level);
        }
        catch{}
        finally{if(writes.TryGetValue(id,out var current)&&current==token)writes.TryRemove(id,out _);}
    }

    internal static void Foreground(nint hwnd)
    {
        if(!active||saved.IsEmpty)return;
        W.GetWindowThreadProcessId(hwnd,out var pid);
        if(pid==0||pid==Environment.ProcessId)return;
        _=Task.Run(async ()=>{
            try
            {
                using var process=System.Diagnostics.Process.GetProcessById((int)pid);
                long born=process.StartTime.Ticks;
                if(restored.TryGetValue(pid,out long stamp)&&stamp==born)return;
                string path=W.TryGetProcessPath(pid)??"";
                if(path.Length==0)return;
                string id=Id(path);
                if(!saved.ContainsKey(id))return;
                await Task.Delay(700);
                if(!active||process.HasExited||W.GetForegroundWindow()!=hwnd)return;
                var sessions=App.AudioMixer.GetActiveSessions(false);
                if(!sessions.Any(s=>s.ProcessId==pid&&s.ExecutablePath.Equals(path,StringComparison.OrdinalIgnoreCase)))return;
                if(!active||process.HasExited||!saved.TryGetValue(id,out var volume))return;
                App.AudioMixer.SetSessionVolume(pid,volume/100f);
                if(restored.Count>256)restored.Clear();
                restored[pid]=born;
            }
            catch{}
        });
    }
}
