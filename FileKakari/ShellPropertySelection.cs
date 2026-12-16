using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace FileKakari;

internal static class ShellPropertySelection
{
    private static readonly Guid DataObjectHandler = new("b8c0bd9f-ed24-455c-83e6-d5390c4fe8c4"); // BHID_DataObject
    private static readonly Guid DataObjectId = typeof(IDataObject).GUID;

    internal static async Task ShowAsync(string[] paths, Action<string> showSingle, Action<IDataObject> showMultiple)
    {
        if (paths.Length == 0) return;
        if (paths.Length == 1)
        {
            if (!await Task.Run(() => Path.Exists(paths[0]))) throw new FileNotFoundException();
            showSingle(paths[0]);
            return;
        }

        // Parsing can touch the network. Only native PIDLs cross the thread boundary.
        // Keep the Shell interfaces and the property sheet on the caller's STA.
        var ids = new IntPtr[paths.Length];
        try
        {
            await Task.Run(() =>
            {
                for (var i = 0; i < paths.Length; i++)
                    Marshal.ThrowExceptionForHR(SHParseDisplayName(paths[i], IntPtr.Zero, out ids[i], 0, IntPtr.Zero));
            });

            Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists((uint)ids.Length, ids, out var items));
            try
            {
                items.BindToHandler(IntPtr.Zero, in DataObjectHandler, in DataObjectId, out var data);
                try { showMultiple(data); }
                finally { Marshal.ReleaseComObject(data); }
            }
            finally { Marshal.ReleaseComObject(items); }
        }
        finally
        {
            foreach (var id in ids) Marshal.FreeCoTaskMem(id);
        }
    }

    internal static void ShowMerged(IDataObject data) =>
        Marshal.ThrowExceptionForHR(SHMultiFileProperties(data, 0));

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(IntPtr bindContext, in Guid handler, in Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IDataObject data);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr id,
        uint attributes, IntPtr attributesOut);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHCreateShellItemArrayFromIDLists(uint count, [In] IntPtr[] ids, out IShellItemArray items);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHMultiFileProperties([MarshalAs(UnmanagedType.Interface)] IDataObject data, uint flags);
}
