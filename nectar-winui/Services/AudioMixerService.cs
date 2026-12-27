using System.Diagnostics;
using System.Runtime.InteropServices;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record AudioSessionItem(
    uint ProcessId,
    string DisplayName,
    string ExecutablePath,
    float Volume,
    bool IsMuted,
    byte[]? IconBgra,
    int IconWidth,
    int IconHeight);

public sealed class AudioMixerService
{
    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    /// <summary>
    /// Enumerates active per-app audio sessions strictly on-demand while the Volume Flyout is open.
    /// Zero idle polling, [PreserveSig] on every COM method, deterministic Marshal.ReleaseComObject.
    /// </summary>
    public List<AudioSessionItem> GetActiveSessions(bool icons=true)
    {
        var results = new List<AudioSessionItem>();
        object? enumeratorObj = null;
        IMMDevice? device = null;
        object? mgrObj = null;
        IAudioSessionEnumerator? sessionEnum = null;

        try
        {
            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type is null) return results;
            enumeratorObj = Activator.CreateInstance(type);
            if (enumeratorObj is not IMMDeviceEnumerator enumerator) return results;

            if ((enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device is null) && (enumerator.GetDefaultAudioEndpoint(0, 0, out device) != 0 || device is null)) return results;

            Guid iid = IidIAudioSessionManager2;
            if (device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out mgrObj) != 0 || mgrObj is not IAudioSessionManager2 mgr)
                return results;

            if (mgr.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null) return results;
            if (sessionEnum.GetCount(out int count) != 0 || count <= 0) return results;

            var seenPids = new HashSet<uint>();
            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? ctrl = null;
                try
                {
                    if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl is null) continue;
                    if (ctrl is not IAudioSessionControl2 ctrl2) continue;

                    // Skip system sounds session
                    if (ctrl2.IsSystemSoundsSession() == 0) continue;

                    if (ctrl2.GetProcessId(out uint pid) != 0 || pid == 0) continue;
                    if (!seenPids.Add(pid)) continue;

                    // Only include active or inactive (not expired = 2)
                    if (ctrl.GetState(out int state) == 0 && state == 2) continue;

                    if (ctrl is not ISimpleAudioVolume simpleVol) continue;
                    float vol = 1.0f;
                    bool muted = false;
                    _ = simpleVol.GetMasterVolume(out vol);
                    _ = simpleVol.GetMute(out muted);

                    string exePath = Win32InteropHelper.TryGetProcessPath(pid) ?? string.Empty;
                    string displayName = string.Empty;
                    try
                    {
                        if (ctrl.GetDisplayName(out string? rawName) == 0 && !string.IsNullOrWhiteSpace(rawName) && !rawName.StartsWith('@'))
                        {
                            displayName = rawName.Trim();
                        }
                    }
                    catch { }

                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        try
                        {
                            using var p = Process.GetProcessById((int)pid);
                            displayName = !string.IsNullOrWhiteSpace(p.ProcessName) ? p.ProcessName : $"App {pid}";
                        }
                        catch
                        {
                            displayName = string.IsNullOrWhiteSpace(exePath)
                                ? $"App {pid}"
                                : Path.GetFileNameWithoutExtension(exePath);
                        }
                    }

                    byte[]? iconBgra = null;
                    int iconW = 0, iconH = 0;
                    if (icons && !string.IsNullOrWhiteSpace(exePath) && DockService.TryExtractFileIconBgra(exePath, out var bgra, out int w, out int h))
                    {
                        iconBgra = bgra;
                        iconW = w;
                        iconH = h;
                    }

                    results.Add(new AudioSessionItem(
                        pid,
                        displayName,
                        exePath,
                        Math.Clamp(vol, 0f, 1f),
                        muted,
                        iconBgra,
                        iconW,
                        iconH));
                }
                catch { }
                finally
                {
                    SafeRelease(ctrl);
                }
            }
        }
        catch { }
        finally
        {
            SafeRelease(sessionEnum);
            SafeRelease(mgrObj);
            SafeRelease(device);
            SafeRelease(enumeratorObj);
        }

        return results;
    }

    public void SetSessionVolume(uint targetPid, float volume01)
    {
        ModifySession(targetPid, simpleVol =>
        {
            Guid ctx = Guid.Empty;
            _ = simpleVol.SetMasterVolume(Math.Clamp(volume01, 0f, 1f), ref ctx);
        });
    }

    public void SetSessionMute(uint targetPid, bool muted)
    {
        ModifySession(targetPid, simpleVol =>
        {
            Guid ctx = Guid.Empty;
            _ = simpleVol.SetMute(muted, ref ctx);
        });
    }

    public void SetSessionVolumeAndUnmute(uint targetPid, float volume01)
    {
        ModifySession(targetPid, simpleVol =>
        {
            Guid ctx = Guid.Empty;
            _ = simpleVol.SetMute(false, ref ctx);
            _ = simpleVol.SetMasterVolume(Math.Clamp(volume01, 0f, 1f), ref ctx);
        });
    }

    private static void ModifySession(uint targetPid, Action<ISimpleAudioVolume> action)
    {
        object? enumeratorObj = null;
        IMMDevice? device = null;
        object? mgrObj = null;
        IAudioSessionEnumerator? sessionEnum = null;

        try
        {
            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type is null) return;
            enumeratorObj = Activator.CreateInstance(type);
            if (enumeratorObj is not IMMDeviceEnumerator enumerator) return;

            if ((enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device is null) && (enumerator.GetDefaultAudioEndpoint(0, 0, out device) != 0 || device is null)) return;
            Guid iid = IidIAudioSessionManager2;
            if (device.Activate(ref iid, 23, IntPtr.Zero, out mgrObj) != 0 || mgrObj is not IAudioSessionManager2 mgr)
                return;

            if (mgr.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null) return;
            if (sessionEnum.GetCount(out int count) != 0) return;

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? ctrl = null;
                try
                {
                    if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl is null) continue;
                    if (ctrl is IAudioSessionControl2 ctrl2 &&
                        ctrl2.GetProcessId(out uint pid) == 0 &&
                        pid == targetPid &&
                        ctrl is ISimpleAudioVolume simpleVol)
                    {
                        action(simpleVol);
                    }
                }
                finally
                {
                    SafeRelease(ctrl);
                }
            }
        }
        catch { }
        finally
        {
            SafeRelease(sessionEnum);
            SafeRelease(mgrObj);
            SafeRelease(device);
            SafeRelease(enumeratorObj);
        }
    }

    private static void SafeRelease(object? comObj)
    {
        if (comObj is null) return;
        try
        {
            if (Marshal.IsComObject(comObj)) Marshal.ReleaseComObject(comObj);
        }
        catch { }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionCount, out IAudioSessionControl? session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl vtable slots
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
        // IAudioSessionControl2 slots
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float fLevel, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
}
