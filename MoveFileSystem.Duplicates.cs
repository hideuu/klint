using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PCAssistant;

internal static partial class MoveFileSystem
{
    const uint GenericRead = 0x80000000;

    internal static IEnumerable<(string Path, FileAttributes Attributes)> EnumerateCleanupDirectory(
        string root, string directory)
    {
        string sentinel = Path.Combine(directory, ".klint-enumerate");
        string drive = DriveOf(root);
        CheckPath(root, drive, sentinel);
        using var parent = new PinnedParent(drive, sentinel);
        var entries = new System.IO.Enumeration.FileSystemEnumerable<(string Path, FileAttributes Attributes)>(
            Path.GetDirectoryName(parent.FilePath)!, (ref System.IO.Enumeration.FileSystemEntry entry) =>
                (Path.Combine(directory, entry.FileName.ToString()), entry.Attributes),
            new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
        foreach (var entry in entries)
            yield return entry;
    }

    internal sealed class DuplicateRead : IDisposable
    {
        readonly PinnedParent parent;
        readonly SafeFileHandle handle;

        internal FileStream Stream { get; }
        internal DuplicateCandidate Candidate { get; }
        internal uint LinkCount { get; }
        internal ulong LastWrite { get; }
        internal bool IsSystem { get; }

        internal DuplicateRead(string root, string path, string? expectedIdentity, bool movable = false)
        {
            string drive = DriveOf(root);
            CheckPath(root, drive, path);
            parent = new PinnedParent(drive, path);
            try
            {
                handle = Open(parent.FilePath, GenericRead | (movable ? Delete : 0), ShareRead);
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
                    throw LastError("The file could not be opened for comparison.");
                string? identity = Identity(handle, out _);
                if (identity == null || (expectedIdentity != null && identity != expectedIdentity) ||
                    FinalPath(handle) != parent.FilePath)
                    throw new IOException("The file changed or is unavailable. Scan the folder again.");
                CheckSingleDataStream(handle);
                Stream = new FileStream(handle, FileAccess.Read, 64 * 1024);
                Candidate = new DuplicateCandidate(path, identity, Stream.Length);
                LinkCount = info.Links;
                LastWrite = ((ulong)info.LastWriteHigh << 32) | info.LastWriteLow;
                IsSystem = (info.Attributes & FileAttributes.System) != 0;
            }
            catch
            {
                handle?.Dispose();
                parent.Dispose();
                throw;
            }
        }

        internal void Stage(DuplicateStage stage)
        {
            parent.CheckAttributes();
            if (Identity(handle, out _) != Candidate.Identity || FinalPath(handle) != parent.FilePath ||
                !GetFileInformationByHandle(handle, out var info) || info.Links != 1)
                throw new IOException("The copy changed or now has multiple hard links.");
            Rename(handle, stage.Handle, Path.GetFileName(stage.Path));
        }

        public void Dispose()
        {
            Stream.Dispose();
            parent.Dispose();
        }
    }

    static void CheckSingleDataStream(SafeFileHandle handle)
    {
        // FILE_STREAM_INFO begins with NextEntryOffset and the UTF-16 name length. A normal
        // unnamed stream is the only stream and leaves NextEntryOffset set to zero.
        const int fileStreamInfo = 7;
        var info = new byte[128];
        if (!GetFileInformationByHandleEx(handle, fileStreamInfo, info, (uint)info.Length) ||
            BitConverter.ToUInt32(info, 0) != 0 ||
            BitConverter.ToUInt32(info, 4) != 14 ||
            System.Text.Encoding.Unicode.GetString(info, 24, 14) != "::$DATA")
            throw new IOException("The file may have alternate data streams.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        [Out] byte[] info, uint size);

    internal sealed class DuplicateStage : IDisposable
    {
        readonly PinnedParent rootParent;
        internal SafeFileHandle Handle { get; }
        internal string Path { get; }

        internal DuplicateStage(string root, string path)
        {
            string drive = DriveOf(root);
            CheckPath(root, drive, path);
            var driveInfo = new DriveInfo(drive);
            if (driveInfo.DriveType != DriveType.Fixed || driveInfo.DriveFormat != "NTFS")
                throw new IOException("Recycle Bin cleanup requires a local fixed NTFS drive.");
            Path = path;
            string folder = System.IO.Path.GetDirectoryName(path)!;
            if (!string.Equals(System.IO.Path.GetDirectoryName(folder), root.TrimEnd('\\'),
                    StringComparison.Ordinal) &&
                !string.Equals(System.IO.Path.GetDirectoryName(folder), root, StringComparison.Ordinal))
                throw new IOException("The cleanup staging folder must be directly inside the scanned root.");

            rootParent = new PinnedParent(drive, folder);
            try
            {
                using var user = WindowsIdentity.GetCurrent();
                string dacl = $"D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;{user.User!.Value})";
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(dacl, 1, out var descriptor, out _))
                    throw LastError("Could not protect the cleanup staging folder.");
                try
                {
                    Handle = CreateChildDirectory(rootParent.Handle, System.IO.Path.GetFileName(folder),
                        ShareRead | ShareWrite, descriptor);
                }
                finally { LocalFree(descriptor); }

                if (FinalPath(Handle) != rootParent.FilePath)
                    throw new IOException("The cleanup staging folder changed.");
            }
            catch
            {
                Handle?.Dispose();
                rootParent.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Handle.Dispose();
            rootParent.Dispose();
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision,
        out IntPtr descriptor, out uint size);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr memory);
}
