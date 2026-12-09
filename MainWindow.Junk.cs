using System.IO;
using System.Windows;
using Microsoft.Data.Sqlite;

namespace PCAssistant;

public partial class MainWindow
{
    sealed class JunkRow(JunkScan scan)
    {
        internal JunkScan Scan { get; } = scan;
        public string Name => Scan.Category.Name;
        public string Location => Scan.Category.Root ?? (Scan.Category.Id == -4 ? "All drives · read only" : "Unavailable");
        public string Size => Scan.Bytes is long bytes ? FileRow.FormatSize(bytes) : "Unavailable";
        public long? Items => Scan.Items;
        public int Skipped => Scan.Skipped;
        public bool CanClean => Scan.Candidates.Count > 0;
        public bool Include { get; set; }
    }

    void OpenJunk()
    {
        NavJunk.IsChecked = true;
        MainTabs.SelectedItem = JunkTab;
        CenterTitleText.Text = "Junk";
    }

    void UpdateJunkControls()
    {
        if (JunkGrid == null) return;
        ScanJunkBtn.IsEnabled = JunkGrid.IsEnabled = ReviewJunkBtn.IsEnabled = !IsBusy;
    }

    async void RefreshJunkHistory()
    {
        try { JunkHistoryList.ItemsSource = await Task.Run(RecycleJournal.RecentJunkActions); }
        catch (SqliteException)
        {
            JunkHistoryList.ItemsSource = new[] { "Could not load junk cleanup history." };
        }
    }

    async void ScanJunk_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        ClearPlan();
        SetCommandWorking(true);
        try { ReportPreview(await ScanJunk()); }
        finally { SetCommandWorking(false); }
    }

    async Task<bool> ScanJunk()
    {
        OpenJunk();
        JunkGrid.ItemsSource = null;
        JunkStatus.Text = "Scanning temp, browser caches, and the Recycle Bin…";
        JunkRecovery.Text = "";
        try
        {
            var categories = JunkService.Categories();
            var rows = await Task.Run(() => categories.Select(JunkService.ScanCategory).Select(scan => new JunkRow(scan)).ToArray());
            JunkGrid.ItemsSource = rows;
            var review = await Task.Run(() => JunkService.Recover(categories));
            JunkRecovery.Text = string.Join("\n", review);
            int skipped = rows.Sum(row => row.Skipped);
            CommandStatus.Text = JunkStatus.Text = $"Junk scan complete. Skipped {skipped:N0} files or folders. " +
                "Check the categories to preview for cleanup.";
            if (review.Count > 0)
                CommandStatus.Text += $" {review.Count:N0} earlier actions need review. See Junk for their paths.";
            return true;
        }
        catch (Exception e) when (e is IOException or SqliteException)
        {
            CommandStatus.Text = JunkStatus.Text = "Junk scan could not complete. Scan again to retry.";
            return false;
        }
    }

    void JunkChoice_Click(object sender, RoutedEventArgs e) => ClearPlan();

    void ReviewJunk_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        ClearPlan();
        ReportPreview(StageJunkCleanup());
    }

    bool StageJunkCleanup()
    {
        OpenJunk();
        var selected = Array.AsReadOnly(JunkGrid.Items.OfType<JunkRow>()
            .Where(row => row.Include && row.CanClean).Select(row => row.Scan).ToArray());
        int count = selected.Sum(scan => scan.Candidates.Count);
        if (count == 0)
        {
            CommandStatus.Text = JunkStatus.Text = "Scan junk and check at least one category to review its files.";
            return false;
        }

        long bytes = selected.Sum(scan => scan.Bytes!.Value);
        string paths = string.Join("\n\n", selected.Select(scan => scan.Category.Name + "\n" +
            string.Join("\n", scan.Candidates.Select(item =>
                $"{item.File.FullPath} → Recycle Bin ({item.File.Size:N0} bytes)"))));
        var status = JunkStatus;
        return ShowPlan(new PendingPlan(Guid.NewGuid().ToString("N"), null, null, () =>
        {
            var result = JunkService.Execute(selected);
            string summary = $"Junk cleanup recycled {result.Recycled:N0} of {count:N0} files " +
                $"({result.RecycledBytes:N0} bytes). Skipped {result.Skipped:N0} during cleanup.";
            return new PlanExecution(result.Skipped == 0, summary, summary, status, () =>
            {
                JunkGrid.ItemsSource = null;
                JunkRecovery.Text = string.Join("\n\n", result.Details);
                RefreshJunkHistory();
            });
        }), $"Review {count:N0} junk files ({bytes:N0} bytes)", paths,
            "In Windows Recycle Bin, use Restore, then move the file from the staging folder to its original location. Cleanup results show both paths.",
            "Junk cleanup preview ready.");
    }
}
