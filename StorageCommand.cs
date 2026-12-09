using System.Text.RegularExpressions;

namespace PCAssistant;

internal enum StorageCommandKind
{
    Unknown, BiggestVideos, FolderSize, Move, Confirm, Cancel, Undo, Find, Duplicates, Help, ShowSystem, ShowProcesses, KillProcess,
    ScanJunk, CleanJunk
}

internal sealed record StorageCommand(StorageCommandKind Kind, string Argument = "", int? Position = null, string? SortBy = null)
{
    static readonly Regex ProcessesPattern = new(@"^(?:show|list)\s+processes(?:\s+sort(?:\s+by)?\s+(?<sort>name|pid|cpu|ram)|(?:\s+(?<filter>.+?))?(?:\s+sort(?:\s+by)?\s+(?<sort>name|pid|cpu|ram))?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex KillPattern = new(@"^kill\s+(?:process\s+)?(?<pid>[0-9]+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex MovePattern = new(
        @"^move\s+(?:the\s+)?(?<item>that|first|second|third|fourth|fifth|(?<number>[1-9][0-9]*)(?:st|nd|rd|th)?)\b(?:\s+one)?\s+to\s+(?<folder>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static StorageCommand Parse(string text)
    {
        text = text.Trim();
        string normalized = text.ToLowerInvariant();
        switch (normalized)
        {
            case "biggest videos":
            case "find biggest videos":
            case "show biggest videos":
            case "show me the biggest videos":
                return new(StorageCommandKind.BiggestVideos);
            case "confirm": return new(StorageCommandKind.Confirm);
            case "show duplicates":
            case "find duplicates":
            case "duplicates": return new(StorageCommandKind.Duplicates);
            case "cancel": return new(StorageCommandKind.Cancel);
            case "undo":
            case "undo last move":
                return new(StorageCommandKind.Undo);
            case "help": return new(StorageCommandKind.Help);
            case "scan junk": return new(StorageCommandKind.ScanJunk);
            case "clean junk": return new(StorageCommandKind.CleanJunk);
            case "show cpu":
            case "show ram":
            case "show disk":
            case "show network":
            case "show system":
            case "show all":
                return new(StorageCommandKind.ShowSystem, normalized[5..]);
        }

        var processes = ProcessesPattern.Match(text);
        if (processes.Success)
            return new(StorageCommandKind.ShowProcesses, Unquote(processes.Groups["filter"].Value),
                SortBy: processes.Groups["sort"].Success ? processes.Groups["sort"].Value.ToLowerInvariant() : null);
        var kill = KillPattern.Match(text);
        if (kill.Success && int.TryParse(kill.Groups["pid"].Value, out int pid))
            return new(StorageCommandKind.KillProcess, Position: pid);

        if (text.StartsWith("how big is ", StringComparison.OrdinalIgnoreCase))
        {
            string folder = Unquote(text["how big is ".Length..].TrimEnd('?'));
            if (folder.Length > 0) return new(StorageCommandKind.FolderSize, folder);
        }
        if (text.StartsWith("find ", StringComparison.OrdinalIgnoreCase))
        {
            string term = Unquote(text["find ".Length..]);
            if (term.Length > 0) return new(StorageCommandKind.Find, term);
        }

        var move = MovePattern.Match(text);
        if (move.Success)
        {
            string folder = Unquote(move.Groups["folder"].Value);
            string item = move.Groups["item"].Value.ToLowerInvariant();
            int? position = item switch
            {
                "that" => null,
                "first" => 1,
                "second" => 2,
                "third" => 3,
                "fourth" => 4,
                "fifth" => 5,
                _ => int.TryParse(move.Groups["number"].Value, out int number) ? number : 0
            };
            if (folder.Length > 0 && position != 0) return new(StorageCommandKind.Move, folder, position);
        }
        return new(StorageCommandKind.Unknown);
    }

    static string Unquote(string value)
    {
        value = value.Trim();
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
    }
}
