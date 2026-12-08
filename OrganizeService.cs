using System.Globalization;
using System.IO;

namespace PCAssistant;

internal sealed record OrganizeSuggestion(FileRow File, string? Destination, string Status, MovePlan? Action);
internal sealed record OrganizeResult(MovePlan Action, MoveOutcome Outcome);

internal static class OrganizeService
{
    internal static Dictionary<string, string> DefaultCategories() => ParseCategories("""
        .doc,.docx,.odt,.pdf,.rtf,.txt,.md,.csv,.xls,.xlsx,.ods,.ppt,.pptx,.odp=Documents
        .jpg,.jpeg,.png,.gif,.bmp,.tif,.tiff,.heic,.webp,.raw,.dng=Photos
        .mp4,.mov,.m4v,.avi,.mkv,.wmv,.webm=Videos
        .mp3,.wav,.flac,.aac,.m4a,.ogg=Audio
        .zip,.7z,.rar,.tar,.gz,.bz2=Archives
        """);

    internal static Dictionary<string, string> ParseCategories(string text)
    {
        var categories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !ValidName(parts[1]))
                throw new IOException($"Use an extension and a folder name on each line, such as .pdf=Documents. Check {line}.");

            foreach (string value in parts[0].Split(',', StringSplitOptions.TrimEntries))
            {
                string extension = value.StartsWith('.') ? value : "." + value;
                if (extension.Length < 2 || extension[1..].Contains('.') || !ValidName(extension) ||
                    !categories.TryAdd(extension.ToLowerInvariant(), parts[1]))
                    throw new IOException($"Check the invalid or repeated extension {value}.");
            }
        }
        return categories;
    }

    internal static List<OrganizeSuggestion> Preview(long rootId, string root,
                                                    IReadOnlyDictionary<string, string> categories)
    {
        var suggestions = new List<OrganizeSuggestion>();
        foreach (var file in Db.GetIndexedRows(rootId, root))
        {
            if (!categories.TryGetValue(file.Ext, out string? category))
            {
                suggestions.Add(new OrganizeSuggestion(file, null, "Review · unmapped file type", null));
                continue;
            }
            if (!ValidName(category))
                throw new IOException($"Choose a valid folder name for the {file.Ext} category.");

            string year = file.ModifiedLocal.Year.ToString("D4", CultureInfo.InvariantCulture);
            string destination = Path.Combine(root, category, year, file.Name);
            if (string.Equals(file.FullPath, destination, StringComparison.OrdinalIgnoreCase))
                continue;
            var suggestion = PreviewDestination(rootId, root, file, destination);
            suggestions.Add(suggestion.Action == null ? suggestion
                : suggestion with { Status = $"Ready · {file.Ext} → {category} · modified in {year}" });
        }

        var collisions = suggestions.Where(s => s.Action != null)
            .GroupBy(s => s.Destination, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return suggestions.Select(s => s.Action != null && collisions.Contains(s.Action.Destination)
            ? s with { Status = "Review · another file has the same proposed destination", Action = null }
            : s).ToList();
    }

    internal static OrganizeSuggestion Override(long rootId, string root, FileRow file, string destination)
    {
        destination = destination.Trim();
        if (destination.Length == 0 || Path.EndsInDirectorySeparator(destination))
            throw new IOException("Enter a destination file path inside the scanned folder.");

        try
        {
            return PreviewDestination(rootId, root, file, Path.GetFullPath(destination, root));
        }
        catch (ArgumentException ex)
        {
            throw new IOException("Enter a valid destination file path.", ex);
        }
    }

    internal static List<OrganizeResult> Execute(IReadOnlyList<MovePlan> selected) =>
        MoveJournal.ExecuteBatch(selected.ToArray());

    static OrganizeSuggestion PreviewDestination(long rootId, string root, FileRow file, string destination)
    {
        if (string.Equals(file.FullPath, destination, StringComparison.OrdinalIgnoreCase))
            return new OrganizeSuggestion(file, destination, "Already sorted", null);
        if (file.MoveIdentity is not { } identity)
            return new OrganizeSuggestion(file, destination, "Review · rescan to record file identity", null);

        try
        {
            MoveFileSystem.Validate(root, file.FullPath, destination, identity, allowMissingFolders: true);
            var plan = new MovePlan(Guid.NewGuid().ToString("N"), rootId, root, file.FullPath,
                destination, identity, null);
            return new OrganizeSuggestion(file, destination, "Ready", plan);
        }
        catch (IOException ex)
        {
            return new OrganizeSuggestion(file, destination, "Review · " + ex.Message, null);
        }
    }

    static bool ValidName(string name) =>
        name.Length is > 0 and <= 255 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !name.EndsWith('.') && !name.EndsWith(' ');
}
