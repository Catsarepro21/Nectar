// Built separately against the Windows .NET Framework. No WinUI setup, timers or polling.
// Running Restore-Taskbar.exe directly also recovers Explorer after a failed startup.
using System;
using System.Runtime.InteropServices;
using System.Threading;

internal static class TaskbarRecovery
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);
    [DllImport("user32.dll")]
    static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attr, ref int value, int size);
    [DllImport("kernel32.dll")]
    static extern IntPtr OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")]
    static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles, bool all, uint timeout);

    static int Main(string[] args)
    {
        if (args.Length != 0)
        {
            int parentId;
            Guid id;
            if (args.Length != 2 || !int.TryParse(args[0], out parentId)
                || !Guid.TryParseExact(args[1], "N", out id)) return 2;
            var parent = OpenProcess(0x00100000, false, parentId); // SYNCHRONIZE only
            if (parent == IntPtr.Zero) return 3;
            try
            {
                string name = @"Local\Nectar.Recovery." + id.ToString("N");
                using (var stop = EventWaitHandle.OpenExisting(name))
                using (var ready = EventWaitHandle.OpenExisting(name + ".Ready"))
                {
                    var handles = new[] { stop.SafeWaitHandle.DangerousGetHandle(), parent };
                    ready.Set();
                    uint result = WaitForMultipleObjects(2, handles, false, uint.MaxValue);
                    GC.KeepAlive(stop);
                    if (result == 0) return 0; // Normal shutdown already restored the taskbar.
                }
            }
            catch (WaitHandleCannotBeOpenedException) { return 4; }
            finally { CloseHandle(parent); }
        }

        foreach (string cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            IntPtr hwnd = IntPtr.Zero;
            while ((hwnd = FindWindowEx(IntPtr.Zero, hwnd, cls, null)) != IntPtr.Zero)
            {
                int uncloak = 0;
                DwmSetWindowAttribute(hwnd, 13, ref uncloak, sizeof(int)); // DWMWA_CLOAK
                ShowWindowAsync(hwnd, 8); // SW_SHOWNA
            }
        }
        return 0;
    }
}
