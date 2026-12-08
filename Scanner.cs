using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace PCAssistant;

public record ScanResult(int Files, int Skipped, bool Completed);

public static class Scanner
{
    // Symlinks/junctions and cloud placeholders (OneDrive "online only") are skipped.
    // .NET has no named members for the two "recall" flags, so use their raw Win32 values.
    const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    const FileAttributes SkipAttrs = FileAttributes.ReparsePoint | FileAttributes.Offline |
                                     RecallOnOpen | RecallOnDataAccess;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetDiskFreeSpaceW(string lpRootPathName, out uint sectorsPerCluster,
        out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string lpFileName, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInfo info);

    [StructLayout(LayoutKind.Sequential)]
    struct ByHandleFileInfo
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    static long ClusterSizeFor(string root)
    {
        try
        {
            string? volume = Path.GetPathRoot(root);
            if (volume != null && GetDiskFreeSpaceW(volume, out uint spc, out uint bps, out _, out _))
                return (long)spc * bps;
        }
        catch { }
        return 4096;
    }

    static long SizeOnDisk(string path, long logical, long cluster)
    {
        long actual = logical;
        uint low = GetCompressedFileSizeW(path, out uint high);
        if (!(low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0))
            actual = ((long)high << 32) | low;
        if (actual == 0) return 0;
        return (actual + cluster - 1) / cluster * cluster;
    }

    // Returns an ID shared by all hard links to the same data, or null if the file has only one link.
    static string? HardLinkId(string path)
    {
        // Access 0 = query attributes only. Share 7 = read|write|delete. 3 = OPEN_EXISTING. 0x02000000 = BACKUP_SEMANTICS.
        using var h = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (h.IsInvalid) return null;
        if (!GetFileInformationByHandle(h, out var info)) return null;
        if (info.NumberOfLinks <= 1) return null;
        return $"{info.VolumeSerialNumber:x}-{info.FileIndexHigh:x}-{info.FileIndexLow:x}";
    }

    public static ScanResult Scan(long rootId, string root, IProgress<int>? progress, CancellationToken ct)
    {
        using var conn = Db.Open();
        long gen = Db.NextGeneration(conn, rootId);
        long cluster = ClusterSizeFor(root);
        var skippedDirs = new List<string>();
        int skipped = 0, count = 0;
        bool completed = true;

        using var tx = conn.BeginTransaction();
        using var up = conn.CreateCommand();
        up.Transaction = tx;
        up.CommandText = @"
INSERT INTO Files(RootId,RelPath,Name,Ext,Size,SizeOnDisk,ModifiedUtc,Generation,FileId)
VALUES($root,$rel,$name,$ext,$size,$disk,$mod,$gen,$fid)
ON CONFLICT(RootId,RelPath) DO UPDATE SET
    Name=$name, Ext=$ext, Size=$size, SizeOnDisk=$disk, ModifiedUtc=$mod, Generation=$gen, FileId=$fid;";
        var pRoot = up.Parameters.Add("$root", SqliteType.Integer);
        var pRel = up.Parameters.Add("$rel", SqliteType.Text);
        var pName = up.Parameters.Add("$name", SqliteType.Text);
        var pExt = up.Parameters.Add("$ext", SqliteType.Text);
        var pSize = up.Parameters.Add("$size", SqliteType.Integer);
        var pDisk = up.Parameters.Add("$disk", SqliteType.Integer);
        var pMod = up.Parameters.Add("$mod", SqliteType.Text);
        var pGen = up.Parameters.Add("$gen", SqliteType.Integer);
        var pFid = up.Parameters.Add("$fid", SqliteType.Text);

        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) { completed = false; break; }
            string dir = stack.Pop();

            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().ToList(); }
            catch { skippedDirs.Add(dir); skipped++; continue; }

            foreach (var e in entries)
            {
                try
                {
                    if ((e.Attributes & SkipAttrs) != 0) { skipped++; continue; }

                    if (e is DirectoryInfo) { stack.Push(e.FullName); continue; }
                    if (e is not FileInfo f) continue;

                    pRoot.Value = rootId;
                    pRel.Value = Path.GetRelativePath(root, f.FullName);
                    pName.Value = f.Name;
                    pExt.Value = f.Extension.ToLowerInvariant();
                    pSize.Value = f.Length;
                    pDisk.Value = SizeOnDisk(f.FullName, f.Length, cluster);
                    pMod.Value = f.LastWriteTimeUtc.ToString("o");
                    pGen.Value = gen;
                    string? fid = HardLinkId(f.FullName);
                    pFid.Value = fid == null ? DBNull.Value : fid;
                    up.ExecuteNonQuery();

                    count++;
                    if (count % 500 == 0) progress?.Report(count);
                }
                catch { skipped++; }
            }
        }

        if (completed)
        {
            bool rootFailed = skippedDirs.Any(d => Path.GetRelativePath(root, d) == ".");
            if (!rootFailed)
            {
                // Keep rows under folders we couldn't read, then drop everything else that wasn't seen.
                foreach (var d in skippedDirs)
                {
                    using var keep = conn.CreateCommand();
                    keep.Transaction = tx;
                    keep.CommandText = "UPDATE Files SET Generation=$g WHERE RootId=$r AND Generation<$g " +
                                       "AND substr(RelPath,1,length($p))=$p";
                    keep.Parameters.AddWithValue("$g", gen);
                    keep.Parameters.AddWithValue("$r", rootId);
                    keep.Parameters.AddWithValue("$p", Path.GetRelativePath(root, d) + "\\");
                    keep.ExecuteNonQuery();
                }
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM Files WHERE RootId=$r AND Generation<$g";
                del.Parameters.AddWithValue("$r", rootId);
                del.Parameters.AddWithValue("$g", gen);
                del.ExecuteNonQuery();
            }
        }

        tx.Commit();
        Db.SaveScanInfo(rootId, skipped, completed);
        progress?.Report(count);
        return new ScanResult(count, skipped, completed);
    }
}