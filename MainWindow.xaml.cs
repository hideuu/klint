using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace PCAssistant;

public partial class MainWindow : Window
{
    long? rootId;
    string? rootPath;
    CancellationTokenSource? cts;
    bool analyzing;
    MovePlan? pendingPlan;

    public MainWindow()
    {
        InitializeComponent();
        Db.Init();
        MoveJournal.Init();
    }

    static readonly string[]?[] Filters =
    {
        null,
        new[] { ".xlsx", ".xls", ".csv", ".ods" },
        new[] { ".pdf", ".doc", ".docx", ".txt", ".rtf", ".pptx" },
        new[] { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp" },
        new[] { ".mp4", ".mkv", ".mov", ".avi", ".webm" },
    };

    void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog();
        if (dlg.ShowDialog(this) != true) return;

        ClearPlan();
        rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dlg.FolderName));
        rootId = Db.GetOrCreateRoot(rootPath);
        FolderText.Text = rootPath;
        ScanBtn.IsEnabled = true;
        InvalidateStorage();
        RefreshRecovery();
        RunSearch();
        UpdateMoveButtons();
    }

    async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (rootId == null || rootPath == null || cts != null || analyzing) return;

        ClearPlan();
        long id = rootId.Value;
        string path = rootPath;
        cts = new CancellationTokenSource();
        var token = cts.Token;

        ScanBtn.IsEnabled = false;
        ChooseBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;
        AnalyzeBtn.IsEnabled = false;
        UpdateMoveButtons();
        StatusText.Text = "Scanning...";

        var progress = new Progress<int>(n => StatusText.Text = $"Scanning... {n:N0} files");
        try
        {
            var result = await Task.Run(() => Scanner.Scan(id, path, progress, token));
            StatusText.Text = result.Completed
                ? $"Scan done: {result.Files:N0} files, {result.Skipped:N0} skipped."
                : $"Scan cancelled after {result.Files:N0} files. Old rows kept.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Scan failed: " + ex.Message;
        }
        finally
        {
            cts.Dispose();
            cts = null;
            ScanBtn.IsEnabled = true;
            ChooseBtn.IsEnabled = true;
            CancelBtn.IsEnabled = false;
            AnalyzeBtn.IsEnabled = true;
            InvalidateStorage();
            RefreshRecovery();
            RunSearch(keepStatus: true);
            UpdateMoveButtons();
        }
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => cts?.Cancel();

    void Search_Click(object sender, RoutedEventArgs e) => RunSearch();

    void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) RunSearch();
    }

    void RunSearch(bool keepStatus = false, bool resetSort = false)
    {
        ClearPlan();
        if (rootId == null || rootPath == null) return;

        var exts = Filters[Math.Max(0, FilterBox.SelectedIndex)];
        var rows = Db.Search(rootId.Value, rootPath, SearchBox.Text.Trim(), exts);
        Results.ItemsSource = rows;
        if (resetSort)
        {
            Results.Items.SortDescriptions.Clear();
            foreach (var column in Results.Columns) column.SortDirection = null;
        }

        if (!keepStatus)
        {
            string filter = exts == null ? "all types" : ((System.Windows.Controls.ComboBoxItem)FilterBox.SelectedItem).Content.ToString()!;
            StatusText.Text = $"{rows.Count:N0} result(s) | filter: {filter} | sorted by size";
        }
    }

    void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is FileRow row && File.Exists(row.FullPath))
            Process.Start("explorer.exe", $"/select,\"{row.FullPath}\"");
    }

    void Results_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearPlan();
        UpdateMoveButtons();
    }

    void Results_Sorting(object sender, DataGridSortingEventArgs e) => ClearPlan();
    void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ClearPlan();
    void FilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => ClearPlan();

    void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, MainTabs)) ClearPlan();
    }

    void UpdateMoveButtons()
    {
        if (MoveBtn == null || UndoBtn == null || Results == null) return;
        UndoBtn.IsEnabled = rootId != null && cts == null && !analyzing;
        MoveBtn.IsEnabled = UndoBtn.IsEnabled && Results.SelectedItem is FileRow;
    }

    void Move_Click(object sender, RoutedEventArgs e)
    {
        if (rootId is not { } id || rootPath is not { } path || cts != null || analyzing ||
            Results.SelectedItem is not FileRow row) return;

        ClearPlan();
        var dialog = new OpenFolderDialog { Title = "Choose a destination inside the active folder", InitialDirectory = path };
        if (dialog.ShowDialog(this) == true)
            StagePlan(() => MoveJournal.PreviewMove(id, path, row, dialog.FolderName), $"Move the selected file {row.Name}.");
    }

    void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (rootId is not { } id || rootPath is not { } path || cts != null || analyzing) return;
        StageUndo(id, path);
    }

    void StageUndo(long id, string path) =>
        StagePlan(() => MoveJournal.PreviewUndo(id, path), "Reverse the last completed move for this folder.", refreshAfterPreview: true);

    void StagePlan(Func<MovePlan> preview, string reason, bool refreshAfterPreview = false)
    {
        ClearPlan();
        MovePlan? plan = null;
        try
        {
            plan = preview();
        }
        catch (IOException ex)
        {
            CommandStatus.Text = ex.Message;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            CommandStatus.Text = "Klint could not read the move journal. Check the recovery notice before retrying.";
        }
        finally
        {
            if (refreshAfterPreview) RefreshAfterAction();
        }

        if (plan == null) return;
        pendingPlan = plan;
        PlanTitle.Text = plan.UndoOf == null ? "Review move" : "Review undo";
        PlanPaths.Text = $"From\n{plan.Source}\n\nTo\n{plan.Destination}";
        string recovery = plan.UndoOf == null
            ? "Use Undo last move to restore the file when its original path is free."
            : "This restores the original location. You can move the file again.";
        PlanDetails.Text = $"{reason} {recovery}";
        CommandStatus.Text = "Review the paths, then confirm or cancel.";
        ConfirmPlanBtn.Tag = plan.Id;
        PlanCard.Visibility = Visibility.Visible;
    }

    void ClearPlan(string message = "The preview expired. Start the move or undo again.")
    {
        if (pendingPlan == null) return;
        pendingPlan = null;
        ConfirmPlanBtn.Tag = null;
        PlanCard.Visibility = Visibility.Collapsed;
        CommandStatus.Text = message;
    }

    void ConfirmPlan_Click(object sender, RoutedEventArgs e) => ConfirmPlan(ConfirmPlanBtn.Tag as string);
    void CancelPlan_Click(object sender, RoutedEventArgs e) => CancelPlan();

    void CancelPlan()
    {
        if (pendingPlan == null)
            CommandStatus.Text = "There is no preview to cancel.";
        else
            ClearPlan("Preview cancelled.");
    }

    void ConfirmPlan(string? displayedId)
    {
        var plan = pendingPlan;
        ClearPlan();
        if (plan == null || plan.Id != displayedId || plan.RootId != rootId || plan.Root != rootPath || cts != null || analyzing)
        {
            CommandStatus.Text = "There is no active preview to confirm.";
            return;
        }

        try
        {
            CommandStatus.Text = MoveJournal.Execute(plan);
        }
        catch (IOException ex)
        {
            CommandStatus.Text = ex.Message;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            CommandStatus.Text = "Klint could not update the move journal. Check the recovery notice before retrying.";
        }
        finally
        {
            RefreshAfterAction();
        }
    }

    void RefreshAfterAction()
    {
        InvalidateStorage();
        RefreshRecovery();
        RunSearch(keepStatus: true);
    }

    void RefreshRecovery()
    {
        if (rootId is not { } id || rootPath is not { } path) return;
        try
        {
            var review = MoveJournal.Recover(id, path);
            RecoveryNotice.Header = $"Moves needing review ({review.Count})";
            RecoveryPaths.Text = string.Join(Environment.NewLine + Environment.NewLine, review);
            RecoveryNotice.Visibility = review.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            RecoveryNotice.Header = "Move recovery could not run";
            RecoveryPaths.Text = "Choose this folder again to retry recovery.";
            RecoveryNotice.Visibility = Visibility.Visible;
        }
    }

    void InvalidateStorage()
    {
        SizeTree.ItemsSource = null;
        StorageStatus.Text = "Click Analyze sizes to build the folder tree.";
    }

    // ---------- Storage tab ----------

    async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (cts != null || analyzing) return;
        if (rootId == null || rootPath == null)
        {
            StorageStatus.Text = "Choose a folder and scan it first.";
            return;
        }

        long id = rootId.Value;
        string path = rootPath;
        ClearPlan();
        SetAnalyzing(true);
        StorageStatus.Text = "Calculating...";

        try
        {
            var result = await Task.Run(() => StorageTree.Build(id, path));
            SizeTree.ItemsSource = new[] { result.Root };

            var parts = new List<string>
            {
                $"{result.Files:N0} files in {result.Folders:N0} folders",
                $"total {result.Root.SizeText} ({result.Root.OnDiskText} on disk)"
            };
            if (result.HardLinkBytes > 0)
                parts.Add($"{FileRow.FormatSize(result.HardLinkBytes)} of hard links counted once");

            string status = string.Join(" | ", parts);
            if (result.Info.LastScanLocal == null)
                status += "\nRescan once to record skipped items and hard links.";
            else
            {
                status += $"\nLast scan {result.Info.LastScanLocal:yyyy-MM-dd HH:mm}.";
                if (result.Info.Skipped > 0)
                    status += $" {result.Info.Skipped:N0} items were skipped (no access, shortcuts, cloud-only) and are NOT in these totals.";
                if (!result.Info.Completed)
                    status += " That scan was cancelled, so totals may be incomplete.";
            }
            StorageStatus.Text = status;
        }
        catch (Exception ex)
        {
            StorageStatus.Text = "Analyze failed: " + ex.Message;
        }
        finally
        {
            SetAnalyzing(false);
        }
    }

    void SetAnalyzing(bool value)
    {
        analyzing = value;
        ScanBtn.IsEnabled = !value;
        ChooseBtn.IsEnabled = !value;
        AnalyzeBtn.IsEnabled = !value;
        UpdateMoveButtons();
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (SizeTree.SelectedItem is FolderNode node && Directory.Exists(node.FullPath))
            Process.Start("explorer.exe", $"\"{node.FullPath}\"");
    }
}
