using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using PCAssistant.Controls;

namespace PCAssistant;

public partial class MainWindow
{
    const string CommandHelp = "Try biggest videos, find NAME, show duplicates, how big is FOLDER, move that to FOLDER, " +
        "move second to FOLDER, undo, confirm, or cancel. Use a path relative to the chosen folder to disambiguate. " +
        "System commands include show cpu, show ram, show disk, show network, and show system. " +
        "Use show processes, list processes NAME sort by cpu, kill process PID, scan junk, or clean junk.";

    async void CommandRun_Click(object sender, RoutedEventArgs e) => await SubmitCommand();

    async void CommandBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                await SubmitCommand();
                break;
            case Key.Up:
            case Key.Down:
                e.Handled = true;
                RecallCommand(e.Key == Key.Up ? -1 : 1);
                break;
        }
    }

    IReadOnlyList<FileRow>? lastCommandFiles;

    async Task SubmitCommand()
    {
        string text = CommandBox.Text.Trim();
        if (text.Length == 0 || IsBusy) return;
        RememberCommand(text);
        AddTranscript(text, isUser: true);
        if (CenterTitleText.Text == "klint")
            CenterTitleText.Text = text.Length > 48 ? text[..48] + "…" : text;
        CommandBox.Clear();
        var command = StorageCommand.Parse(text);
        switch (command.Kind)
        {
            case StorageCommandKind.Confirm: await ConfirmPlan(ConfirmPlanBtn.Tag as string); return;
            case StorageCommandKind.Cancel: CancelPlan(); return;
        }
        if (MainTabs.SelectedItem != ChatTab &&
            command.Kind is not (StorageCommandKind.ShowProcesses or StorageCommandKind.KillProcess or
                StorageCommandKind.ScanJunk or StorageCommandKind.CleanJunk))
        {
            NavChat.IsChecked = true;
            MainTabs.SelectedItem = ChatTab;
        }

        ClearPlan();
        lastCommandFiles = null;
        int context = previewContext;
        SetCommandWorking(true);
        bool completed = false;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            if (command.Kind == StorageCommandKind.Move && context != previewContext)
                CommandStatus.Text = "The results changed. Submit the move command again.";
            else
                completed = await RunCommand(command);
        }
        catch (IOException ex)
        {
            CommandStatus.Text = ex.Message;
        }
        catch (SqliteException)
        {
            CommandStatus.Text = "Klint could not read the index. Try the command again.";
        }
        finally
        {
            SetCommandWorking(false);
        }

        AddTranscript(CommandStatus.Text, files: lastCommandFiles);
        if (pendingPlan == null) ShowFeedback(completed ? BrainState.Success : BrainState.Error);
    }

    async Task<bool> RunCommand(StorageCommand command)
    {
        if (command.Kind == StorageCommandKind.Help)
        {
            CommandStatus.Text = CommandHelp;
            return true;
        }
        if (command.Kind == StorageCommandKind.Unknown)
        {
            CommandStatus.Text = $"Command not recognized. {CommandHelp}";
            return false;
        }
        if (command.Kind == StorageCommandKind.ShowSystem)
        {
            CommandStatus.Text = systemSnapshot?.Format(command.Argument) ?? "Collecting system metrics…";
            return true;
        }
        if (command.Kind == StorageCommandKind.ShowProcesses) return ShowProcesses(command);
        if (command.Kind == StorageCommandKind.KillProcess && command.Position is { } pid)
            return await StageProcessEnd(pid, null);
        if (command.Kind == StorageCommandKind.ScanJunk) return await ScanJunk();
        if (command.Kind == StorageCommandKind.CleanJunk) return StageJunkCleanup();
        if (rootId is not { } id || rootPath is not { } root)
        {
            CommandStatus.Text = "Choose a folder first.";
            return false;
        }

        switch (command.Kind)
        {
            case StorageCommandKind.BiggestVideos:
                SearchBox.Clear();
                FilterBox.SelectedIndex = 4;
                RunSearch(resetSort: true);
                lastCommandFiles = Results.Items.Cast<FileRow>().Take(5).ToList();
                CommandStatus.Text = Results.Items.Count == 0
                    ? "No videos found in the index."
                    : $"Showing {Results.Items.Count:N0} videos by largest logical size first.";
                return true;
            case StorageCommandKind.Find:
                SearchBox.Text = command.Argument;
                FilterBox.SelectedIndex = 0;
                RunSearch(resetSort: true);
                lastCommandFiles = Results.Items.Cast<FileRow>().Take(5).ToList();
                CommandStatus.Text = $"Found {Results.Items.Count:N0} name matches for {command.Argument}.";
                return true;
            case StorageCommandKind.FolderSize:
                return await ShowFolderSize(id, root, command.Argument);
            case StorageCommandKind.Move:
                return StageCommandMove(id, root, command);
            case StorageCommandKind.Undo:
                return StageUndo(id, root);
            case StorageCommandKind.Duplicates:
                MainTabs.SelectedItem = DuplicatesTab;
                return await FindDuplicates(id, root);
            default:
                throw new InvalidOperationException($"Unexpected command: {command.Kind}");
        }
    }

    async Task<bool> ShowFolderSize(long id, string root, string argument)
    {
        string path = ResolveRootPath(root, argument);
        CommandStatus.Text = "Calculating folder size from the index...";
        var tree = await Task.Run(() => StorageTree.Build(id, root));
        var folder = FindIndexedFolder(tree.Root, path, argument);
        if (folder == null || (folder.Files == 0 && tree.Info.LastScanLocal == null))
        {
            CommandStatus.Text = $"No indexed files found for {argument}. Scan the chosen folder to refresh the index.";
            return false;
        }

        string status = $"{folder.FullPath}\n{folder.SizeText} logical · {folder.OnDiskText} on disk · {folder.FilesText} (indexed)";
        if (tree.Info.Skipped > 0) status += $" · {tree.Info.Skipped:N0} items skipped across the scan";
        if (tree.Info.LastScanLocal != null && !tree.Info.Completed) status += " · last scan was cancelled";
        CommandStatus.Text = status;
        return true;
    }

    bool StageCommandMove(long id, string root, StorageCommand command)
    {
        if (MainTabs.SelectedItem != FindTab && MainTabs.SelectedItem != ChatTab)
        {
            CommandStatus.Text = "Run a search or open Find before submitting a move command.";
            return false;
        }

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
            return false;
        }

        string destination = ResolveRootPath(root, command.Argument);
        if (command.Position != null) Results.SelectedItem = row;
        return StagePlan(() => MoveJournal.PreviewMove(id, root, row, destination),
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
