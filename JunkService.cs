using System.IO;

namespace PCAssistant;

internal sealed record JunkCategory(long Id, string Name, string? Root);
internal sealed record JunkCandidate(DuplicateCandidate File, ulong LastWrite);
internal sealed record JunkScan(JunkCategory Category, IReadOnlyList<JunkCandidate> Candidates,
                                int Skipped, long? Bytes, long? Items);

internal static class JunkService
{
    internal static IReadOnlyList<JunkCategory> Categories()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return
        [
            new(-1, "User temp", FixedPath("Temp")),
            new(-2, "Chrome cache", FixedPath(@"Google\Chrome\User Data\Default\Cache\Cache_Data")),
            new(-3, "Edge cache", FixedPath(@"Microsoft\Edge\User Data\Default\Cache\Cache_Data")),
            new(-4, "Recycle Bin", null)
        ];

        string? FixedPath(string relative) => Path.IsPathFullyQualified(local) ? Path.Combine(local, relative) : null;
    }

    internal static JunkScan ScanCategory(JunkCategory category)
    {
        if (category.Id == -4)
        {
            var bin = RecycleBin.Query();
            return new(category, [], 0, bin?.Bytes, bin?.Items);
        }
        if (category.Root is not { } root)
            return new(category, [], 1, null, null);

        const FileAttributes unsupported = Scanner.SkipAttrs | FileAttributes.System;
        var candidates = new List<JunkCandidate>();
        var directories = new Stack<string>();
        directories.Push(root);
        int skipped = 0;
        while (directories.TryPop(out string? directory))
        {
            try
            {
                foreach (var entry in MoveFileSystem.EnumerateCleanupDirectory(root, directory))
                {
                    if (IsStage(entry.Path)) continue;
                    if ((entry.Attributes & unsupported) != 0)
                    {
                        skipped++;
                        continue;
                    }
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        directories.Push(entry.Path);
                        continue;
                    }
                    try
                    {
                        using var file = new MoveFileSystem.DuplicateRead(root, entry.Path, null);
                        if (file.LinkCount == 1 && !file.IsSystem)
                            candidates.Add(new(file.Candidate, file.LastWrite));
                        else
                            skipped++;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { skipped++; }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { skipped++; }
        }
        return new(category, candidates.AsReadOnly(), skipped, candidates.Sum(item => item.File.Size), candidates.Count);
    }

    internal static IReadOnlyList<string> Recover(IReadOnlyList<JunkCategory> categories) =>
        MoveJournal.Exclusive(() =>
        {
            var review = new List<string>();
            foreach (var category in categories)
            {
                if (category.Root == null) continue;
                using var journal = new RecycleJournal(category.Id, category.Root);
                review.AddRange(journal.Recover());
            }
            return review.AsReadOnly();
        });

    internal static DuplicateCleanupResult Execute(IReadOnlyList<JunkScan> selected)
    {
        var snapshot = selected.Select(scan => scan with { Candidates = scan.Candidates.ToArray() }).ToArray();
        var allowed = Categories();
        if (snapshot.Any(scan => scan.Category.Root == null || !allowed.Contains(scan.Category)))
            throw new IOException("Choose a category from the fixed junk cleanup locations.");
        return DuplicateService.RunRecycleBatch(() => ExecuteCore(snapshot, null));
    }

    static DuplicateCleanupResult ExecuteCore(JunkScan[] selected, Func<string, bool>? recycle)
    {
        int recycled = 0, skipped = 0;
        long bytes = 0;
        var details = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scan in selected)
        {
            if (scan.Category is not { Id: < 0 and not -4, Root: { } root })
                throw new IOException("Choose a cleanup category with a local junk folder.");
            using var journal = new RecycleJournal(scan.Category.Id, root);
            var review = journal.Recover();
            if (review.Count > 0)
            {
                details.AddRange(review);
                skipped += scan.Candidates.Count;
                continue;
            }

            foreach (var expected in scan.Candidates)
            {
                string path = expected.File.FullPath;
                try
                {
                    if (Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).Any(IsStage) ||
                        !seen.Add(path))
                        throw new IOException("This path cannot be cleaned.");
                    using var file = new MoveFileSystem.DuplicateRead(root, path, expected.File.Identity, movable: true);
                    if (file.LinkCount != 1 || file.IsSystem || file.Candidate.Size != expected.File.Size ||
                        file.LastWrite != expected.LastWrite)
                        throw new IOException("The file changed after the scan.");

                    var action = journal.Begin(expected.File);
                    string outcome = DuplicateService.Recycle(journal, action, root, file, recycle);
                    if (outcome == "done")
                    {
                        recycled++;
                        bytes += expected.File.Size;
                        details.Add($"Recycled {path}\nRecycle Bin restore path {action.Stage}");
                        continue;
                    }
                    details.Add(outcome == "review"
                        ? $"Check {path} and {action.Stage} or the Recycle Bin."
                        : $"Windows did not recycle {path}. The file is at its original path.");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    details.Add($"Skipped {path}. {e.Message}");
                }
                skipped++;
            }
        }
        return new(recycled, skipped, bytes, details.AsReadOnly());
    }

    static bool IsStage(string path) =>
        Path.GetFileName(path).StartsWith(DuplicateService.StagePrefix, StringComparison.OrdinalIgnoreCase);
}
