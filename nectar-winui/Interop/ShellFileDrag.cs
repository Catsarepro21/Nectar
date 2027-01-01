using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Windows.ApplicationModel.DataTransfer;

namespace Nectar.WinUI.Interop;

/// <summary>Native shell IDataObject + CF_HDROP bridge for desktop drag targets.
/// Invoked only by a deliberate mouse gesture on the shelf's file icon.</summary>
public static class ShellFileDrag
{
    private const int DragDropDrop = 0x00040100, DragDropCancel = 0x00040101, DragDropUseDefaultCursors = 0x00040102;
    private const uint MkLButton = 1, EffectCopy = 1, EffectMove = 2;
    private const short CfHdrop = 15;

    [ComVisible(true), Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool escapePressed, uint keyState);
        [PreserveSig] int GiveFeedback(uint effect);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class DropSource : IDropSource
    {
        public int QueryContinueDrag(bool escapePressed, uint keyState) => escapePressed
            ? DragDropCancel : (keyState & MkLButton) == 0 ? DragDropDrop : 0;
        public int GiveFeedback(uint effect) => DragDropUseDefaultCursors;
    }

    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int DoDragDrop(
        [MarshalAs(UnmanagedType.Interface)] IDataObject data,
        [MarshalAs(UnmanagedType.Interface)] IDropSource source, uint allowed, out uint effect);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHParseDisplayName(
        string name, IntPtr bind, out IntPtr pidl, uint attrsIn, out uint attrsOut);
    [DllImport("shell32.dll")] private static extern IntPtr ILClone(IntPtr pidl);
    [DllImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ILRemoveLastID(IntPtr pidl);
    [DllImport("shell32.dll")] private static extern IntPtr ILFindLastID(IntPtr pidl);
    [DllImport("shell32.dll")] private static extern void ILFree(IntPtr pidl);
    [DllImport("shell32.dll")] private static extern int SHCreateDataObject(
        IntPtr folder, uint count, [In] IntPtr[] children, IntPtr inner, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IDataObject data);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFileW(
        IntPtr drop, uint index, System.Text.StringBuilder? path, uint capacity);

    private static FORMATETC FileFormat() => new()
    {
        cfFormat = CfHdrop, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1,
        tymed = TYMED.TYMED_HGLOBAL, ptd = IntPtr.Zero
    };

    private static T WithDataObject<T>(string path, Func<IDataObject, T> use)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("File drag requires an STA dispatcher.");
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new FileNotFoundException("This file is no longer available.", path);
        int hr = OleInitialize(IntPtr.Zero);
        Marshal.ThrowExceptionForHR(hr);
        IntPtr full = IntPtr.Zero, parent = IntPtr.Zero;
        IDataObject? data = null;
        try
        {
            Marshal.ThrowExceptionForHR(SHParseDisplayName(Path.GetFullPath(path), IntPtr.Zero, out full, 0, out _));
            parent = ILClone(full);
            if (parent == IntPtr.Zero || !ILRemoveLastID(parent)) throw new InvalidOperationException("Could not resolve parent folder.");
            var iid = typeof(IDataObject).GUID;
            Marshal.ThrowExceptionForHR(SHCreateDataObject(parent, 1, [ILFindLastID(full)], IntPtr.Zero, ref iid, out data));
            var format = FileFormat();
            if (data.QueryGetData(ref format) != 0) throw new InvalidOperationException("Windows did not provide CF_HDROP.");
            return use(data);
        }
        finally
        {
            if (data is not null && Marshal.IsComObject(data)) Marshal.ReleaseComObject(data);
            if (parent != IntPtr.Zero) ILFree(parent);
            if (full != IntPtr.Zero) Marshal.FreeCoTaskMem(full);
            OleUninitialize();
        }
    }

    public static DataPackageOperation Start(string path, bool allowMove) => WithDataObject(path, data =>
    {
        int hr = DoDragDrop(data, new DropSource(), EffectCopy | (allowMove ? EffectMove : 0), out uint effect);
        Marshal.ThrowExceptionForHR(hr);
        if (hr != DragDropDrop) return DataPackageOperation.None;
        return (effect & EffectMove) != 0 ? DataPackageOperation.Move :
            (effect & EffectCopy) != 0 ? DataPackageOperation.Copy : DataPackageOperation.None;
    });

#if CI_SMOKE || DEBUG
    internal static string ReadHdropForSmoke(string path) => WithDataObject(path, data =>
    {
        var format = FileFormat();
        data.GetData(ref format, out var medium);
        try
        {
            if (DragQueryFileW(medium.unionmember, uint.MaxValue, null, 0) != 1) return "";
            uint length = DragQueryFileW(medium.unionmember, 0, null, 0);
            var result = new System.Text.StringBuilder(checked((int)length + 1));
            DragQueryFileW(medium.unionmember, 0, result, (uint)result.Capacity);
            return result.ToString();
        }
        finally { ReleaseStgMedium(ref medium); }
    });
#endif
}
