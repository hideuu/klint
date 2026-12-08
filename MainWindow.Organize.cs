using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using PCAssistant.Controls;

namespace PCAssistant;

public partial class MainWindow
{
    const string OrganizePrompt = "Scan the chosen folder, then build suggestions. Check each move you want to preview.";
    const string DuplicatesPrompt = "Find duplicates, choose a keeper in each group, and check the copies you want to recycle.";

    sealed class OrganizeRow(OrganizeSuggestion suggestion)
    {
        public OrganizeSuggestion Suggestion { get; } = suggestion;
        public string Source => Suggestion.File.FullPath;
        public string Reason => Suggestion.Status;
        public string Destination { get; set; } = suggestion.Destination ?? "";
        public bool Include { get; set; }
    }

    sealed class DuplicateRow(int group, DuplicateGroup matches, DuplicateCandidate file)
    {
        public int Group { get; } = group;
        public DuplicateGroup Matches { get; } = matches;
        public DuplicateCandidate File { get; } = file;
        public DuplicateCandidate? Keeper { get; set; }
        public bool Include { get; set; }
        public string Path => File.FullPath;
        public string SizeText => FileRow.FormatSize(File.Size);
        public bool CanKeep => Keeper != File;
        public string KeeperLabel => CanKeep ? "Keep this" : "Keeping";
        public bool CanRecycle => Keeper != null && CanKeep;
    }

    List<OrganizeRow> organizeRows = [];

    void InitializeOrganize()
    {
        OrganizeRules.Text = string.Join(Environment.NewLine, OrganizeService.DefaultCategories()
            .GroupBy(pair => pair.Value)
            .Select(category => $"{string.Join(",", category.Select(pair => pair.Key))}={category.Key}"));
        ResetOrganizeRows();
    }

    void UpdateBatchControls()
    {
        bool ready = rootId != null && !IsBusy;
        BuildOrganizeBtn.IsEnabled = ready;
        ReviewOrganizeBtn.IsEnabled = ready && OrganizeGrid.HasItems;
        OrganizeGrid.IsEnabled = ready;
        OrganizeFilter.IsEnabled = ready;
        OrganizeRuleEditor.IsEnabled = ready;
        FindDuplicatesBtn.IsEnabled = ready;
        ReviewCleanupBtn.IsEnabled = ready && DuplicatesGrid.HasItems;
        DuplicatesGrid.IsEnabled = ready;
    }

    void InvalidateBatchRows()
    {
        ResetOrganizeRows();
        DuplicatesGrid.ItemsSource = null;
        DuplicatesStatus.Text = DuplicatesPrompt;
    }

    void ResetOrganizeRows()
    {
        organizeRows = [];
        OrganizeGrid.ItemsSource = null;
        OrganizeFilter.ItemsSource = new[] { "All types", "Review queue" };
        OrganizeFilter.SelectedIndex = 0;
        OrganizeStatus.Text = OrganizePrompt;
    }

    void OrganizeRules_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (OrganizeGrid == null || organizeRows.Count == 0) return;
        ClearPlan();
        ResetOrganizeRows();
        OrganizeStatus.Text = "Rules changed. Build new suggestions.";
        UpdateBatchControls();
    }

    void OrganizeFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OrganizeGrid == null || OrganizeFilter.SelectedItem is not string filter) return;
        ClearPlan();
        OrganizeGrid.ItemsSource = organizeRows.Where(row => filter switch
        {
            "All types" => true,
            "Review queue" => row.Suggestion.Action == null,
            "(no extension)" => row.Suggestion.File.Ext.Length == 0,
            _ => row.Suggestion.File.Ext.Equals(filter, StringComparison.OrdinalIgnoreCase)
        }).ToList();
        UpdateBatchControls();
    }

    void BatchChoice_Changed(object sender, RoutedEventArgs e) => ClearPlan();

    void BatchDestination_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox { IsKeyboardFocusWithin: true }) ClearPlan();
    }

    async void BuildOrganize_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || rootId is not { } id || rootPath is not { } root) return;
        ClearPlan();
        ResetOrganizeRows();
        string rules = OrganizeRules.Text;
        SetCommandWorking(true);
        OrganizeStatus.Text = "Building suggestions from the index...";
        try
        {
            var suggestions = await Task.Run(() => OrganizeService.Preview(id, root, OrganizeService.ParseCategories(rules)));
            organizeRows = suggestions.Select(suggestion => new OrganizeRow(suggestion)).ToList();
            OrganizeFilter.ItemsSource = new[] { "All types", "Review queue" }.Concat(suggestions
                .Select(suggestion => suggestion.File.Ext.Length == 0 ? "(no extension)" : suggestion.File.Ext)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(extension => extension, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            OrganizeFilter.SelectedIndex = 0;
            int ready = suggestions.Count(suggestion => suggestion.Action != null);
            int review = suggestions.Count - ready;
            OrganizeStatus.Text = $"{ready:N0} suggested moves · {review:N0} in the review queue. " +
                "Set a destination file path where needed. Only checked rows in the current filter are included.";
            ShowFeedback(BrainState.Success);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or SqliteException)
        {
            OrganizeStatus.Text = ex.Message;
            ShowFeedback(BrainState.Error);
        }
        finally
        {
            SetCommandWorking(false);
        }
        AddTranscript(OrganizeStatus.Text);
    }

    void ReviewOrganize_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || rootId is not { } id || rootPath is not { } root) return;
        ClearPlan();
        string? currentSource = null;
        try
        {
            var selected = OrganizeGrid.Items.OfType<OrganizeRow>().Where(row => row.Include).ToArray();
            if (selected.Length == 0) throw new IOException("Check the moves you want to preview.");
            var actions = new List<MovePlan>();
            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in selected)
            {
                currentSource = row.Source;
                if (string.IsNullOrWhiteSpace(row.Destination))
                    throw new IOException("Enter a destination file path.");
                var suggestion = row.Destination.Equals(row.Suggestion.Destination, StringComparison.Ordinal) &&
                                 row.Suggestion.Action != null
                    ? row.Suggestion
                    : OrganizeService.Override(id, root, row.Suggestion.File, row.Destination);
                var action = suggestion.Action ?? throw new IOException(suggestion.Status);
                if (!destinations.Add(action.Destination))
                    throw new IOException($"Another checked file has the same destination. Choose a different file path.\n{action.Destination}");
                actions.Add(action);
            }

            var snapshot = actions.ToArray();
            string paths = string.Join("\n\n", actions.Zip(selected, (action, row) =>
                $"From  {action.Source}\nTo    {action.Destination}\n{(action.Destination == row.Suggestion.Destination ? row.Reason : "Edited destination")}"));
            var status = OrganizeStatus;
            string summary = $"{snapshot.Length:N0} selected moves";
            ClearFeedback();
            ReportPreview(ShowPlan(new PendingFilePlan(Guid.NewGuid().ToString("N"), id, root,
                () => ExecuteOrganization(snapshot, status)), $"Review {summary}", paths,
                "Undo last move can restore completed moves in reverse order when their original paths are free.",
                "Organize preview ready."));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or SqliteException)
        {
            CommandStatus.Text = currentSource == null ? ex.Message : $"{currentSource}\n{ex.Message}";
            ReportPreview(false);
        }
    }

    static PlanExecution ExecuteOrganization(MovePlan[] snapshot, TextBlock status)
    {
        var results = OrganizeService.Execute(snapshot);
        int completed = results.Count(result => result.Outcome.Completed);
        string summary = $"Moved {completed:N0} of {snapshot.Length:N0} selected files.";
        string detail = string.Join("\n\n", results.Select(result =>
            $"{result.Action.Source}\n{result.Outcome.Message}"));
        return new PlanExecution(completed == snapshot.Length, $"{summary}\n\n{detail}", summary, status);
    }

    async void FindDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || rootId is not { } id || rootPath is not { } root) return;
        ClearPlan();
        SetCommandWorking(true);
        bool completed;
        try
        {
            completed = await FindDuplicates(id, root);
        }
        finally
        {
            SetCommandWorking(false);
        }
        AddTranscript(CommandStatus.Text);
        ShowFeedback(completed ? BrainState.Success : BrainState.Error);
    }

    async Task<bool> FindDuplicates(long id, string root)
    {
        DuplicatesGrid.ItemsSource = null;
        DuplicatesStatus.Text = "Comparing indexed files by size, SHA-256, and content...";
        try
        {
            var groups = await Task.Run(() => DuplicateService.Find(id, root));
            DuplicatesGrid.ItemsSource = groups.SelectMany((group, index) =>
                group.Files.Select(file => new DuplicateRow(index + 1, group, file))).ToList();
            DuplicatesStatus.Text = DuplicatesGrid.HasItems
                ? $"{groups.Count:N0} duplicate groups found. Choose a keeper and check each copy to recycle."
                : "No duplicate groups found among readable indexed files.";
            CommandStatus.Text = DuplicatesStatus.Text;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            CommandStatus.Text = DuplicatesStatus.Text = ex.Message;
            return false;
        }
    }

    void ChooseKeeper_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || sender is not Button { DataContext: DuplicateRow chosen }) return;
        ClearPlan();
        foreach (var row in DuplicatesGrid.Items.OfType<DuplicateRow>().Where(row => row.Group == chosen.Group))
        {
            row.Keeper = chosen.File;
            row.Include = false;
        }
        DuplicatesGrid.Items.Refresh();
        DuplicatesStatus.Text = $"Keeper for group {chosen.Group} set. Check the copies you want to recycle.";
    }

    void ReviewCleanup_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || rootId is not { } id || rootPath is not { } root) return;
        ClearPlan();
        var selections = DuplicatesGrid.Items.OfType<DuplicateRow>()
            .Where(row => row.Include && row.CanRecycle)
            .GroupBy(row => row.Group)
            .Select(group =>
            {
                var first = group.First();
                return new DuplicateSelection(first.Matches, first.Keeper!,
                    Array.AsReadOnly(group.Select(row => row.File).ToArray()));
            }).ToArray();
        if (selections.Length == 0)
        {
            CommandStatus.Text = "Choose a keeper, then check the copies you want to recycle.";
            ReportPreview(false);
            return;
        }

        var snapshot = Array.AsReadOnly(selections);
        int count = snapshot.Sum(selection => selection.Copies.Count);
        string paths = string.Join("\n\n", snapshot.Select(selection =>
            $"Keep  {selection.Keeper.FullPath}\n" +
            string.Join("\n", selection.Copies.Select(copy => $"Recycle  {copy.FullPath} → Recycle Bin"))));
        var status = DuplicatesStatus;
        ClearFeedback();
        ReportPreview(ShowPlan(new PendingFilePlan(Guid.NewGuid().ToString("N"), id, root, () =>
        {
            var result = DuplicateService.Execute(id, root, snapshot);
            string summary = $"Recycled {result.Recycled:N0} of {count:N0} selected copies. " +
                $"{result.RecycledBytes:N0} bytes sent to the Recycle Bin.";
            if (result.Skipped > 0) summary += $" Skipped {result.Skipped:N0}.";
            string details = string.Join("\n\n", result.Details);
            return new PlanExecution(result.Recycled == count, $"{summary}\n\n{details}", summary, status);
        }), $"Review {count:N0} selected copies", paths,
            "Copies matched by size, SHA-256, and a byte comparison. Windows Restore returns a recycled copy to the staging folder inside the scanned folder. Cleanup results show both paths.",
            "Duplicate cleanup preview ready."));
    }
}
