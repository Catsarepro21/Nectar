using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Services;

internal static class WindowsShare
{
    [ComImport, Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataTransferManagerInterop
    {
        IntPtr GetForWindow(IntPtr hwnd, ref Guid iid);
        void ShowShareUIForWindow(IntPtr hwnd);
    }

    private static FileOpenPicker Picker(Window owner)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
        picker.FileTypeFilter.Add("*");
        return picker;
    }

    internal static async Task<string?> PickOneAsync(Window owner) =>
        (await Picker(owner).PickSingleFileAsync())?.Path;

    // Use a persistent owner. Spotlight and the ring hide before the chooser opens.
    internal static async Task ShowAsync(Window owner, IReadOnlyList<string>? paths)
    {
        var files = new List<StorageFile>();
        if (paths is null)
            files.AddRange(await Picker(owner).PickMultipleFilesAsync());
        else
            foreach (var path in paths)
                files.Add(await StorageFile.GetFileFromPathAsync(path));
        if (files.Count == 0) return;

        var hwnd = WindowNative.GetWindowHandle(owner);
        var interop = DataTransferManager.As<IDataTransferManagerInterop>();
        var iid = new Guid("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");
        var ptr = interop.GetForWindow(hwnd, ref iid);
        DataTransferManager manager;
        try { manager = MarshalInterface<DataTransferManager>.FromAbi(ptr) ?? throw new InvalidOperationException(); }
        finally { Marshal.Release(ptr); }

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Supply(DataTransferManager sender, DataRequestedEventArgs args)
        {
            try
            {
                var data = args.Request.Data;
                data.Properties.Title = files.Count == 1 ? files[0].Name : $"{files.Count} files";
                data.SetStorageItems(files);
                data.RequestedOperation = DataPackageOperation.Copy;
            }
            catch { args.Request.FailWithDisplayText("Check that all selected files are still available."); }
            finally { ready.TrySetResult(true); }
        }
        manager.DataRequested += Supply;
        try
        {
            interop.ShowShareUIForWindow(hwnd);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { manager.DataRequested -= Supply; }
    }
}
