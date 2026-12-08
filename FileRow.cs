using System.IO;

namespace PCAssistant;

public class FileRow
{
    public string Name { get; set; } = "";
    public string Ext { get; set; } = "";
    public string Folder { get; set; } = "";
    public string FullPath { get; set; } = "";
    public long Size { get; set; }
    public long SizeOnDisk { get; set; }
    public DateTime ModifiedLocal { get; set; }
    internal string? MoveIdentity { get; set; }

    public string SizeText => FormatSize(Size);
    public string OnDiskText => FormatSize(SizeOnDisk);
    public string ModifiedText => ModifiedLocal.ToString("yyyy-MM-dd HH:mm");

    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.##} {units[i]}";
    }
}
