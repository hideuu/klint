using System.IO;
using System.Security.Cryptography;

namespace PCAssistant;

internal sealed record DuplicateCandidate(string FullPath, string Identity, long Size);
internal sealed record DuplicateGroup(string Hash, IReadOnlyList<DuplicateCandidate> Files);
internal sealed record DuplicateSelection(DuplicateGroup Group, DuplicateCandidate Keeper,
                                          IReadOnlyList<DuplicateCandidate> Copies);
internal sealed record DuplicateCleanupResult(int Recycled, int Skipped, long RecycledBytes,
                                              IReadOnlyList<string> Details);

internal static class DuplicateService
{
    internal const string StagePrefix = ".klint-recycle-";

    internal static IReadOnlyList<DuplicateGroup> Find(long rootId, string root)
    {
        var live = new Dictionary<string, DuplicateCandidate>(StringComparer.Ordinal);
        foreach (var row in Db.GetIndexedRows(rootId, root))
        {
            if (row.MoveIdentity is not { } identity || live.ContainsKey(identity) || IsStaged(root, row.FullPath))
                continue;
            try
            {
                using var file = new MoveFileSystem.DuplicateRead(root, row.FullPath, identity);
                live.Add(identity, file.Candidate);
            }
            catch (IOException) { } // A stale, inaccessible or unsupported row cannot enter a cleanup preview.
        }

        var groups = new List<DuplicateGroup>();
        foreach (var sameSize in live.Values.GroupBy(file => file.Size).Where(bucket => bucket.Count() > 1))
        {
            var hashes = new Dictionary<string, List<DuplicateCandidate>>(StringComparer.Ordinal);
            foreach (var file in sameSize)
            {
                try
                {
                    using var opened = Open(root, file);
                    string hash = Hash(opened);
                    if (!hashes.TryGetValue(hash, out var files))
                        hashes.Add(hash, files = new List<DuplicateCandidate>());
                    files.Add(file);
                }
                catch (IOException) { }
            }

            foreach (var (hash, files) in hashes.Where(pair => pair.Value.Count > 1))
                AddExactGroups(root, hash, files, groups);
        }
        return groups.OrderByDescending(group => group.Files[0].Size).ToList().AsReadOnly();
    }

    static void AddExactGroups(string root, string hash, List<DuplicateCandidate> files,
                               List<DuplicateGroup> groups)
    {
        while (files.Count > 1)
        {
            var first = files[0];
            files.RemoveAt(0);
            try
            {
                using var representative = Open(root, first);
                VerifyHash(representative, hash);
                var matches = new List<DuplicateCandidate> { first };
                for (int i = 0; i < files.Count;)
                {
                    try
                    {
                        using var candidate = Open(root, files[i]);
                        if (SameBytes(representative, candidate))
                        {
                            matches.Add(files[i]);
                            files.RemoveAt(i);
                            continue;
                        }
                        i++;
                    }
                    catch (IOException) { files.RemoveAt(i); }
                }
                if (matches.Count > 1)
                    groups.Add(new DuplicateGroup(hash, matches.AsReadOnly()));
            }
            catch (IOException) { }
        }
    }

    internal static DuplicateCleanupResult Execute(long rootId, string root, IReadOnlyList<DuplicateSelection> selected)
    {
        var snapshot = selected.Select(selection => new DuplicateSelection(
            new DuplicateGroup(selection.Group.Hash, selection.Group.Files.ToArray()), selection.Keeper,
            selection.Copies.ToArray())).ToArray();
        ValidateSelection(snapshot);
        if (snapshot.Length == 0)
            return new DuplicateCleanupResult(0, 0, 0, Array.Empty<string>());

        return RunRecycleBatch(() => ExecuteCore(rootId, root, snapshot));
    }

    internal static T RunRecycleBatch<T>(Func<T> execute)
    {
        var completion = new TaskCompletionSource<T>();
        var worker = new Thread(() =>
        {
            try { completion.SetResult(MoveJournal.Exclusive(execute)); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "Klint Recycle Bin cleanup" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completion.Task.GetAwaiter().GetResult();
    }

    static void ValidateSelection(IReadOnlyList<DuplicateSelection> selected)
    {
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var selection in selected)
        {
            if (selection.Copies.Count == 0 || !selection.Group.Files.Contains(selection.Keeper) ||
                selection.Copies.Any(copy => !selection.Group.Files.Contains(copy)))
                throw new IOException("Choose a keeper and at least one checked copy from the same group.");
            foreach (var file in selection.Copies.Prepend(selection.Keeper))
            {
                if (!identities.Add(file.Identity) || !paths.Add(file.FullPath))
                    throw new IOException("Each keeper and checked copy must identify a distinct file.");
            }
        }
    }

    static DuplicateCleanupResult ExecuteCore(long rootId, string root, DuplicateSelection[] selections)
    {
        using var journal = new RecycleJournal(rootId, root);
        var pending = journal.Recover();
        if (pending.Count > 0)
            throw new IOException("An earlier cleanup needs review. Check the recorded paths before continuing.");

        var details = new List<string>();
        int recycled = 0;
        int skipped = 0;
        long total = 0;
        foreach (var selection in selections)
        {
            foreach (var copy in selection.Copies)
            {
                try
                {
                    if (IsStaged(root, copy.FullPath) || IsStaged(root, selection.Keeper.FullPath))
                        throw new IOException("Cleanup staging locations cannot be selected.");
                    using var keeper = Open(root, selection.Keeper);
                    VerifyHash(keeper, selection.Group.Hash);
                    using var candidate = Open(root, copy, movable: true);
                    if (candidate.LinkCount != 1)
                        throw new IOException("The checked copy has multiple hard links.");
                    VerifyHash(candidate, selection.Group.Hash);
                    if (!SameBytes(keeper, candidate))
                        throw new IOException("The checked copy differs from the keeper.");
                    var action = journal.Begin(copy);
                    string outcome = Recycle(journal, action, root, candidate);
                    if (outcome == "done")
                    {
                        recycled++;
                        total += copy.Size;
                        details.Add($"Recycled {copy.FullPath}{Environment.NewLine}Recycle Bin restore path {action.Stage}");
                        continue;
                    }
                    if (outcome == "review")
                        details.Add($"Check {copy.FullPath} and {action.Stage} or the Recycle Bin.");
                    else
                        details.Add($"Windows did not recycle {copy.FullPath}. The copy is at its original path.");
                }
                catch (IOException error) { details.Add($"{copy.FullPath}: {error.Message}"); }
                skipped++;
            }
        }
        return new DuplicateCleanupResult(recycled, skipped, total, details.AsReadOnly());
    }

    internal static string Recycle(RecycleJournal journal, RecycleAction action, string root,
                                  MoveFileSystem.DuplicateRead candidate, Func<string, bool>? recycle = null)
    {
        try
        {
            using (var stage = new MoveFileSystem.DuplicateStage(root, action.Stage))
            {
                candidate.Stage(stage);
                candidate.Dispose();
                if ((recycle ?? RecycleBin.TryRecycle)(stage.Path))
                {
                    journal.Finish(action, "done");
                    return "done";
                }
            }
        }
        catch (IOException)
        {
            candidate.Dispose();
        }
        return journal.Reconcile(action);
    }

    internal static IReadOnlyList<string> Recover(long rootId, string root) => MoveJournal.Exclusive(() =>
    {
        using var journal = new RecycleJournal(rootId, root);
        return journal.Recover();
    });

    static bool IsStaged(string root, string path) =>
        Path.GetRelativePath(root, path).StartsWith(StagePrefix, StringComparison.OrdinalIgnoreCase);

    static MoveFileSystem.DuplicateRead Open(string root, DuplicateCandidate file, bool movable = false)
    {
        var opened = new MoveFileSystem.DuplicateRead(root, file.FullPath, file.Identity, movable);
        if (opened.Candidate.Size == file.Size)
            return opened;
        opened.Dispose();
        throw new IOException("The file size changed after the preview.");
    }

    static string Hash(MoveFileSystem.DuplicateRead file)
    {
        file.Stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(file.Stream));
    }

    static void VerifyHash(MoveFileSystem.DuplicateRead file, string expected)
    {
        if (Hash(file) != expected)
            throw new IOException("The file contents changed after the preview.");
    }

    static bool SameBytes(MoveFileSystem.DuplicateRead a, MoveFileSystem.DuplicateRead b)
    {
        a.Stream.Position = b.Stream.Position = 0;
        var left = new byte[64 * 1024];
        var right = new byte[left.Length];
        long remaining = a.Candidate.Size;
        while (remaining > 0)
        {
            int count = (int)Math.Min(remaining, left.Length);
            a.Stream.ReadExactly(left.AsSpan(0, count));
            b.Stream.ReadExactly(right.AsSpan(0, count));
            if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count)))
                return false;
            remaining -= count;
        }
        return true;
    }
}
