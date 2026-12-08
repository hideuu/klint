using System.IO;

namespace PCAssistant;

public class FolderNode
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public long Size { get; set; }
    public long SizeOnDisk { get; set; }
    public int Files { get; set; }
    public double Percent { get; set; }
    public bool IsExpanded { get; set; }
    public List<FolderNode> Children { get; } = new();

    // Files that sit directly in this folder (used to build the "[files here]" row).
    public long DirectSize { get; set; }
    public long DirectDisk { get; set; }
    public int DirectFiles { get; set; }
    internal Dictionary<string, FolderNode> Lookup { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string SizeText => FileRow.FormatSize(Size);
    public string OnDiskText => FileRow.FormatSize(SizeOnDisk);
    public string FilesText => $"{Files:N0} files";
    public string PercentText => $"{Percent:0.#}%";

    internal void Add(long size, long disk)
    {
        Size += size;
        SizeOnDisk += disk;
        Files++;
    }
}

public record TreeResult(FolderNode Root, int Files, int Folders, long HardLinkBytes, RootInfo Info);

public static class StorageTree
{
    public static TreeResult Build(long rootId, string rootPath)
    {
        var rows = Db.GetAllFiles(rootId);
        var root = new FolderNode { Name = rootPath, FullPath = rootPath, IsExpanded = true, Percent = 100 };
        var seenIds = new HashSet<string>();
        long hardLinkBytes = 0;
        int folders = 1;

        foreach (var r in rows)
        {
            long size = r.Size, disk = r.Disk;

            // Hard links: the same data under several names. Count it once.
            if (r.FileId != null && !seenIds.Add(r.FileId))
            {
                hardLinkBytes += disk;
                size = 0;
                disk = 0;
            }

            var parts = r.Rel.Split('\\');
            var node = root;
            node.Add(size, disk);

            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (!node.Lookup.TryGetValue(parts[i], out var child))
                {
                    child = new FolderNode { Name = parts[i], FullPath = Path.Combine(node.FullPath, parts[i]) };
                    node.Lookup[parts[i]] = child;
                    node.Children.Add(child);
                    folders++;
                }
                node = child;
                node.Add(size, disk);
            }

            node.DirectSize += size;
            node.DirectDisk += disk;
            node.DirectFiles++;
        }

        Finish(root);
        return new TreeResult(root, root.Files, folders, hardLinkBytes, Db.GetScanInfo(rootId));
    }

    static void Finish(FolderNode node)
    {
        // So that children add up to the parent, show loose files as their own row.
        if (node.Children.Count > 0 && node.DirectFiles > 0)
        {
            node.Children.Add(new FolderNode
            {
                Name = "[files in this folder]",
                FullPath = node.FullPath,
                Size = node.DirectSize,
                SizeOnDisk = node.DirectDisk,
                Files = node.DirectFiles
            });
        }

        node.Children.Sort((a, b) =>
        {
            int c = b.SizeOnDisk.CompareTo(a.SizeOnDisk);
            return c != 0 ? c : b.Size.CompareTo(a.Size);
        });

        foreach (var child in node.Children)
        {
            child.Percent = node.SizeOnDisk > 0 ? child.SizeOnDisk * 100.0 / node.SizeOnDisk : 0;
            Finish(child);
        }
    }
}