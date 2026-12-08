using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PCAssistant;

internal enum MovePathState { Missing, Match, Other, Unavailable }

internal static partial class MoveFileSystem
{
    const uint Delete = 0x00010000;
    const uint Traverse = 0x00000020;
    const uint ReadAttributes = 0x00000080;
    const uint ShareRead = 1;
    const uint ShareWrite = 2;
    const uint OpenExisting = 3;
    const uint OpenNoRecall = 0x00100000;
    const uint OpenReparsePoint = 0x00200000;
    const uint BackupSemantics = 0x02000000;
    const uint VolumeNameGuid = 1;
    const int FileRenameInformation = 10;
    const int FileIdInfoClass = 18;
    const int FileNotFound = 2;
    const int PathNotFound = 3;

    internal static void Validate(string root, string source, string destination, string identity,
                                  bool allowMissingFolders = false) =>
        CheckMove(root, source, destination, identity, execute: false, allowMissingFolders);

    internal static void Move(string root, string source, string destination, string identity,
                              bool createMissingFolders = false) =>
        CheckMove(root, source, destination, identity, execute: true, createMissingFolders);

    static void CheckMove(string root, string source, string destination, string identity, bool execute,
                          bool allowMissingFolders)
    {
        string drive = DriveOf(root);
        CheckPath(root, drive, source);
        CheckPath(root, drive, destination);
        if (string.IsNullOrEmpty(identity))
            throw new IOException("Rescan the folder before moving this file.");
        if (string.Equals(source, destination, StringComparison.Ordinal))
            throw new IOException("Choose a different destination folder.");

        string? writableParent = execute ? Path.GetDirectoryName(destination) : null;
        using var sourceParent = new PinnedParent(drive, source, writableParent);
        using var sourceHandle = Open(sourceParent.FilePath, Delete, 0);
        if (sourceHandle.IsInvalid)
            throw LastError("The source file could not be opened for moving.");
        if (Identity(sourceHandle, out _) != identity || FinalPath(sourceHandle) != sourceParent.FilePath)
            throw new IOException("The source file changed or is unavailable. Rescan before moving it.");

        using var destinationParent = new PinnedParent(drive, destination, writableParent,
            allowMissingFolders ? root : null, create: execute && allowMissingFolders);
        if (sourceParent.Volume != destinationParent.Volume)
            throw new IOException("The source and destination must be on the same local volume.");
        if (destinationParent.Missing)
            return;

        using var destinationHandle = Open(destinationParent.FilePath, 0, ShareRead);
        if (!destinationHandle.IsInvalid)
            throw new IOException($"A file or folder already exists at {destination}.");
        if (Marshal.GetLastPInvokeError() != FileNotFound)
            throw LastError($"The destination {destination} could not be checked.");

        if (execute)
        {
            sourceParent.CheckAttributes();
            destinationParent.CheckAttributes();
            if (Identity(sourceHandle, out _) != identity || FinalPath(sourceHandle) != sourceParent.FilePath)
                throw new IOException("The source file changed or is unavailable. Rescan before moving it.");
            Rename(sourceHandle, destinationParent.Handle, Path.GetFileName(destination));
        }
    }

    internal static MovePathState Probe(string root, string path, string identity)
    {
        try
        {
            string drive = DriveOf(root);
            CheckPath(root, drive, path);
            using var parent = new PinnedParent(drive, path, allowMissingBelow: root);
            if (parent.Missing)
                return MovePathState.Missing;
            using var file = Open(parent.FilePath, 0, ShareRead);
            if (file.IsInvalid)
                return Marshal.GetLastPInvokeError() == FileNotFound ? MovePathState.Missing : MovePathState.Unavailable;
            if (!GetFileInformationByHandle(file, out var basic) || (basic.Attributes & Scanner.SkipAttrs) != 0 ||
                FinalPath(file) != parent.FilePath)
                return MovePathState.Unavailable;
            if ((basic.Attributes & FileAttributes.Directory) != 0)
                return MovePathState.Other;
            string? live = Identity(file, out _);
            return live == null ? MovePathState.Unavailable
                : live == identity ? MovePathState.Match : MovePathState.Other;
        }
        catch (IOException)
        {
            return MovePathState.Unavailable;
        }
    }

    internal static SafeFileHandle Open(string path, uint access, uint share) =>
        CreateFileW(path, access, share, IntPtr.Zero, OpenExisting,
            OpenNoRecall | OpenReparsePoint | BackupSemantics, IntPtr.Zero);

    internal static string? Identity(SafeFileHandle file, out string? hardLinkId)
    {
        hardLinkId = null;
        if (file.IsInvalid || !GetFileInformationByHandle(file, out var basic) ||
            (basic.Attributes & (Scanner.SkipAttrs | FileAttributes.Directory)) != 0)
            return null;
        if (basic.Links > 1)
            hardLinkId = $"{basic.VolumeSerialNumber:x}-{basic.IndexHigh:x}-{basic.IndexLow:x}";
        if (!GetFileInformationByHandleEx(file, FileIdInfoClass, out var id, (uint)Marshal.SizeOf<FileIdInfo>()) ||
            (id.Low == 0 && id.High == 0))
            return null;
        // NTFS can inherit a deleted destination's creation time on rename.
        return $"{id.VolumeSerialNumber:x16}-{id.High:x16}{id.Low:x16}";
    }

    static string DriveOf(string root)
    {
        if (root.Length < 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\')
            throw new IOException("Choose a folder on a local drive.");
        string drive = root[..3];
        CheckComponents(root[3..].TrimEnd('\\'));
        if (GetDriveTypeW(drive) is not (2 or 3))
            throw new IOException("Only local fixed or removable drives support moving files.");
        return drive;
    }

    static void CheckPath(string root, string drive, string path)
    {
        string prefix = root.TrimEnd('\\') + "\\";
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.Length == prefix.Length ||
            !path.StartsWith(drive, StringComparison.Ordinal))
            throw new IOException("The source and destination must be inside the scanned folder.");
        CheckComponents(path[3..]);
    }

    static void CheckComponents(string relative)
    {
        if (relative.Length == 0)
            return;
        foreach (string component in relative.Split('\\'))
        {
            if (component.Length == 0 || component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                component.EndsWith('.') || component.EndsWith(' '))
                throw new IOException("This path contains an unsupported name.");
        }
    }

    sealed class PinnedParent : IDisposable
    {
        readonly List<SafeFileHandle> handles = new();

        internal string Volume { get; }
        internal string FilePath { get; }
        internal SafeFileHandle Handle => handles[^1];
        internal bool Missing { get; }

        internal PinnedParent(string drive, string path, string? writableParent = null,
                              string? allowMissingBelow = null, bool create = false)
        {
            try
            {
                AddDirectory(@"\\?\" + drive, drive == writableParent, null, false);
                Volume = FinalPath(Handle);
                if (!Volume.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ||
                    !Volume.EndsWith("}\\", StringComparison.Ordinal))
                    throw new IOException("The drive must point directly to a local volume.");
                var format = new StringBuilder(32);
                if (!GetVolumeInformationByHandleW(Handle, IntPtr.Zero, 0, out _, out _, out _,
                        format, (uint)format.Capacity))
                    throw LastError("The volume's file system could not be verified.");
                if (format.ToString() is not ("NTFS" or "ReFS"))
                    throw new IOException("Moving files requires a local NTFS or ReFS volume.");

                string current = Volume.TrimEnd('\\');
                string[] names = path[3..].Split('\\');
                string? creatablePrefix = allowMissingBelow == null ? null : allowMissingBelow.TrimEnd('\\') + "\\";
                for (int i = 0; i < names.Length - 1; i++)
                {
                    current += "\\" + names[i];
                    string local = drive + string.Join('\\', names, 0, i + 1);
                    string? missingName = creatablePrefix != null &&
                        local.StartsWith(creatablePrefix, StringComparison.Ordinal) ? names[i] : null;
                    if (!AddDirectory(current, local == writableParent, missingName, create))
                    {
                        Missing = true;
                        break;
                    }
                    if (FinalPath(Handle) != current)
                        throw new IOException("A folder path changed or uses an alternate name.");
                }
                FilePath = Volume + path[3..];
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        bool AddDirectory(string path, bool allowWrite, string? missingName, bool create)
        {
            // Windows opens the target parent for writing during rename. Every pin still denies delete sharing.
            uint share = ShareRead | (allowWrite ? ShareWrite : 0);
            var handle = Open(path, Traverse | ReadAttributes, share);
            if (handle.IsInvalid && missingName != null &&
                Marshal.GetLastPInvokeError() is FileNotFound or PathNotFound)
            {
                handle.Dispose();
                if (!create)
                    return false;
                CheckAttributes();
                handle = CreateChildDirectory(Handle, missingName, share);
            }
            handles.Add(handle);
            CheckDirectory(handle);
            return true;
        }

        internal void CheckAttributes()
        {
            foreach (var handle in handles)
                CheckDirectory(handle);
        }

        static void CheckDirectory(SafeFileHandle handle)
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
                throw LastError("A source or destination folder could not be opened.");
            if ((info.Attributes & (Scanner.SkipAttrs | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new IOException("A source or destination folder is a link or is unavailable locally.");
        }

        public void Dispose()
        {
            for (int i = handles.Count - 1; i >= 0; i--)
                handles[i].Dispose();
        }
    }

    static SafeFileHandle CreateChildDirectory(SafeFileHandle parent, string name, uint share,
                                               IntPtr securityDescriptor = default)
    {
        var pinnedName = GCHandle.Alloc(name, GCHandleType.Pinned);
        IntPtr objectName = IntPtr.Zero;
        try
        {
            ushort length = checked((ushort)(name.Length * sizeof(char)));
            objectName = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(new UnicodeString { Length = length, MaximumLength = length,
                Buffer = pinnedName.AddrOfPinnedObject() }, objectName, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = objectName,
                SecurityDescriptor = securityDescriptor,
                Attributes = 0x1040 // OBJ_DONT_REPARSE | OBJ_CASE_INSENSITIVE
            };
            const uint fileCreate = 2;
            const uint directoryOnly = 1;
            int status = NtCreateFile(out var directory, Traverse | ReadAttributes, ref attributes, out _,
                IntPtr.Zero, 0, share, fileCreate, directoryOnly, IntPtr.Zero, 0);
            GC.KeepAlive(parent);
            if (status >= 0)
                return directory;
            directory.Dispose();
            throw new IOException($"Windows could not create the folder {name}. " +
                new Win32Exception((int)RtlNtStatusToDosError(status)).Message);
        }
        finally
        {
            Marshal.FreeHGlobal(objectName);
            pinnedName.Free();
        }
    }

    static string FinalPath(SafeFileHandle handle)
    {
        var path = new StringBuilder(512);
        uint size = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, VolumeNameGuid);
        if (size >= path.Capacity && size <= 32768)
        {
            path.EnsureCapacity((int)size);
            size = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, VolumeNameGuid);
        }
        if (size == 0 || size >= path.Capacity)
            throw LastError("The exact local file path could not be verified.");
        return path.ToString();
    }

    static void Rename(SafeFileHandle file, SafeFileHandle directory, string name)
    {
        var fileName = MemoryMarshal.AsBytes(name.AsSpan());
        // FILE_RENAME_INFORMATION aligns RootDirectory and puts WCHARs immediately after FileNameLength.
        int rootOffset = IntPtr.Size;
        int lengthOffset = rootOffset + IntPtr.Size;
        int nameOffset = lengthOffset + sizeof(uint);
        var buffer = new byte[nameOffset + fileName.Length + sizeof(char) + IntPtr.Size];
        Buffer.BlockCopy(BitConverter.GetBytes(directory.DangerousGetHandle().ToInt64()), 0,
            buffer, rootOffset, IntPtr.Size);
        Buffer.BlockCopy(BitConverter.GetBytes(fileName.Length), 0, buffer, lengthOffset, sizeof(uint));
        fileName.CopyTo(buffer.AsSpan(nameOffset));
        int status = NtSetInformationFile(file, out _, buffer, (uint)buffer.Length, FileRenameInformation);
        GC.KeepAlive(directory);
        if (status < 0)
            throw new IOException("Windows could not move the file. " +
                new Win32Exception((int)RtlNtStatusToDosError(status)).Message);
    }

    static IOException LastError(string message) =>
        new(message + " " + new Win32Exception(Marshal.GetLastPInvokeError()).Message);

    [StructLayout(LayoutKind.Sequential)]
    struct ByHandleFileInfo
    {
        public FileAttributes Attributes;
        public uint CreationLow, CreationHigh, LastAccessLow, LastAccessHigh, LastWriteLow, LastWriteHigh;
        public uint VolumeSerialNumber, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileIdInfo
    {
        public ulong VolumeSerialNumber, Low, High;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoStatusBlock
    {
        public IntPtr Status, Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out FileIdInfo info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint GetDriveTypeW(string root);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr volumeName, uint volumeNameLength,
        out uint serial, out uint maximumComponentLength, out uint flags, StringBuilder fileSystem, uint fileSystemLength);

    [DllImport("ntdll.dll")]
    static extern int NtCreateFile(out SafeFileHandle handle, uint desiredAccess, ref ObjectAttributes objectAttributes,
        out IoStatusBlock statusBlock, IntPtr allocationSize, uint fileAttributes, uint shareAccess,
        uint createDisposition, uint createOptions, IntPtr eaBuffer, uint eaLength);

    [DllImport("ntdll.dll")]
    static extern int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock statusBlock,
        byte[] info, uint size, int informationClass);

    [DllImport("ntdll.dll")]
    static extern uint RtlNtStatusToDosError(int status);
}
