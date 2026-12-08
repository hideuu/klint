using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Data.Sqlite;

namespace PCAssistant;

public partial class MainWindow
{
    const string CommandHelp = "Try biggest videos, find NAME, how big is FOLDER, move that to FOLDER, " +
        "move second to FOLDER, undo, confirm, or cancel. Use a path relative to the chosen folder to disambiguate.";

    async void CommandRun_Click(object sender, RoutedEventArgs e) => await SubmitCommand();

    async void CommandBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SubmitCommand();
    }

    async Task SubmitCommand()
    {
        var command = StorageCommand.Parse(CommandBox.Text);
        CommandBox.Clear();
        switch (command.Kind)
        {
            case StorageCommandKind.Confirm: ConfirmPlan(ConfirmPlanBtn.Tag as string); return;
            case StorageCommandKind.Cancel: CancelPlan(); return;
        }

        ClearPlan();
        if (command.Kind is StorageCommandKind.Unknown or StorageCommandKind.Help)
        {
            CommandStatus.Text = command.Kind == StorageCommandKind.Help ? CommandHelp : $"Command not recognized. {CommandHelp}";
            return;
        }
        if (cts != null || analyzing)
        {
            CommandStatus.Text = "Wait for the current scan or size calculation to finish.";
            return;
        }
        if (rootId is not { } id || rootPath is not { } root)
        {
            CommandStatus.Text = "Choose a folder first.";
            return;
        }

        try
        {
            switch (command.Kind)
            {
                case StorageCommandKind.BiggestVideos:
                    SearchBox.Clear();
                    FilterBox.SelectedIndex = 4;
                    RunSearch(resetSort: true);
                    CommandStatus.Text = Results.Items.Count == 0
                        ? "No videos found in the index."
                        : "Showing videos by largest logical size first.";
                    break;
                case StorageCommandKind.Find:
                    SearchBox.Text = command.Argument;
                    FilterBox.SelectedIndex = 0;
                    RunSearch(resetSort: true);
                    CommandStatus.Text = $"Showing name matches for {command.Argument}.";
                    break;
                case StorageCommandKind.FolderSize:
                    await ShowFolderSize(id, root, command.Argument);
                    break;
                case StorageCommandKind.Move:
                    StageCommandMove(id, root, command);
                    break;
                case StorageCommandKind.Undo:
                    StageUndo(id, root);
                    break;
            }
        }
        catch (IOException ex)
        {
            CommandStatus.Text = ex.Message;
        }
        catch (SqliteException)
        {
            CommandStatus.Text = "Klint could not read the index. Try the command again.";
        }
    }

    async Task ShowFolderSize(long id, string root, string argument)
    {
        string path = ResolveRootPath(root, argument);
        SetAnalyzing(true);
        CommandStatus.Text = "Calculating folder size from the index...";
        try
        {
            var tree = await Task.Run(() => StorageTree.Build(id, root));
            var folder = FindIndexedFolder(tree.Root, path, argument);
            if (folder == null || (folder.Files == 0 && tree.Info.LastScanLocal == null))
            {
                CommandStatus.Text = $"No indexed files found for {argument}. Scan the chosen folder to refresh the index.";
                return;
            }

            string status = $"{folder.FullPath}\n{folder.SizeText} logical · {folder.OnDiskText} on disk · {folder.FilesText} (indexed)";
            if (tree.Info.Skipped > 0) status += $" · {tree.Info.Skipped:N0} items skipped across the scan";
            if (tree.Info.LastScanLocal != null && !tree.Info.Completed) status += " · last scan was cancelled";
            CommandStatus.Text = status;
        }
        finally
        {
            SetAnalyzing(false);
        }
    }

    void StageCommandMove(long id, string root, StorageCommand command)
    {
        var selected = Results.SelectedItem as FileRow;
        if (selected != null && !Results.Items.Contains(selected)) selected = null;
        FileRow? row = command.Position is { } position
            ? (position <= Results.Items.Count ? Results.Items[position - 1] as FileRow : null)
            : selected ?? (Results.Items.Count == 1 ? Results.Items[0] as FileRow : null);
        if (row == null)
        {
            CommandStatus.Text = command.Position == null
                ? "Select a result to move, or specify its position in the displayed list."
                : "There is no result at that position.";
            return;
        }

        string destination = ResolveRootPath(root, command.Argument);
        if (command.Position != null) Results.SelectedItem = row;
        StagePlan(() => MoveJournal.PreviewMove(id, root, row, destination),
            command.Position is { } n
                ? $"Move {row.Name}, result {n} in the displayed list."
                : $"Move {row.Name}, the selected or only result.");
    }

    static string ResolveRootPath(string root, string argument)
    {
        string path;
        try
        {
            if (argument.StartsWith(@"\\", StringComparison.Ordinal) || argument.StartsWith("//", StringComparison.Ordinal))
                throw new IOException("Use a local full path or a path relative to the chosen folder.");
            if (Path.IsPathRooted(argument) && !Path.IsPathFullyQualified(argument))
                throw new IOException("Use a full path or a path relative to the chosen folder.");
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(argument, root));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new IOException("Use a valid folder path.", ex);
        }

        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (path != root && !path.StartsWith(prefix, StringComparison.Ordinal))
            throw new IOException("Use a path relative to the selected folder or its exact full path.");
        return path;
    }

    static bool IsSimpleName(string argument) => argument.IndexOfAny(['\\', '/', ':']) < 0;

    static FolderNode? FindIndexedFolder(FolderNode root, string path, string argument)
    {
        FolderNode? exact = root;
        string relative = Path.GetRelativePath(root.FullPath, path);
        if (relative != ".")
            foreach (string directory in relative.Split('\\'))
            {
                if (!exact.Lookup.TryGetValue(directory, out var child))
                {
                    exact = null;
                    break;
                }
                exact = child;
            }

        if (exact != null || !IsSimpleName(argument)) return exact;
        var matches = NamedFolders(root, argument).Take(2).ToArray();
        if (matches.Length > 1)
            throw new IOException($"More than one indexed folder is named {argument}. Use its relative or full path.");
        return matches.FirstOrDefault();
    }

    static IEnumerable<FolderNode> NamedFolders(FolderNode node, string name)
    {
        if (Path.GetFileName(node.FullPath).Equals(name, StringComparison.OrdinalIgnoreCase)) yield return node;
        foreach (var child in node.Lookup.Values)
            foreach (var match in NamedFolders(child, name))
                yield return match;
    }
}
