using System.IO;
using System.Runtime.InteropServices;

namespace PCAssistant;

internal static class RecycleBin
{
    static readonly Guid RecycleBinFolder = new("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");
    static readonly Guid TransferHandler = new("D5E346A1-F753-4932-B403-4574800E2498");
    static readonly Guid ShellItemId = typeof(IShellItem).GUID;
    static readonly Guid TransferSourceId = typeof(ITransferSource).GUID;

    internal static (long Bytes, long Items)? Query()
    {
        var info = new RecycleBinInfo { Size = (uint)Marshal.SizeOf<RecycleBinInfo>() };
        return SHQueryRecycleBinW(null, ref info) == 0 ? (info.Bytes, info.Items) : null;
    }

    // The caller must validate and pin the scanned path. Windows recycles only through its native destination.
    internal static bool TryRecycle(string path)
    {
        IShellItem? source = null, parent = null, destination = null, recycled = null;
        ITransferSource? transfer = null;
        try
        {
            string? root = Path.GetPathRoot(path);
            if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) ||
                root[1] != ':' || root[2] != '\\' ||
                Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                return false;
            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
                return false;
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;

            if (SHCreateItemFromParsingName(path, IntPtr.Zero, in ShellItemId, out source) != 0 ||
                source.GetParent(out parent) != 0 ||
                SHGetKnownFolderItem(in RecycleBinFolder, 0, IntPtr.Zero, in ShellItemId, out destination) != 0 ||
                parent.BindToHandler(IntPtr.Zero, in TransferHandler, in TransferSourceId, out transfer) != 0)
                return false;

            // Shell copy-engine success statuses can be nonzero. Require the resulting Recycle Bin item too.
            return transfer.RecycleItem(source, destination, 0, out recycled) >= 0 && recycled != null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException)
        {
            return false;
        }
        finally
        {
            Release(recycled);
            Release(transfer);
            Release(destination);
            Release(parent);
            Release(source);
        }
    }

    static void Release(object? value)
    {
        if (value != null)
            Marshal.ReleaseComObject(value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid iid, out IShellItem item);

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHGetKnownFolderItem(in Guid folderId, uint flags, IntPtr token, in Guid iid, out IShellItem item);

    [StructLayout(LayoutKind.Sequential)]
    struct RecycleBinInfo
    {
        public uint Size;
        public long Bytes, Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int SHQueryRecycleBinW(string? root, ref RecycleBinInfo info);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr bindContext, in Guid handler, in Guid iid, out ITransferSource transfer);
        [PreserveSig] int GetParent(out IShellItem parent);
    }

    [ComImport, Guid("00ADB003-BDE9-45C6-8E29-D09F9353E108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITransferSource
    {
        [PreserveSig] int Advise(IntPtr sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetProperties(IntPtr properties);
        [PreserveSig] int OpenItem(IShellItem item, uint flags, in Guid iid, out IntPtr result);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, IntPtr name, uint flags, out IShellItem result);
        [PreserveSig] int RecycleItem(IShellItem item, IShellItem destination, uint flags, out IShellItem result);
    }
}
