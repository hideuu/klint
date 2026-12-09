using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using PCAssistant.Controls;

namespace PCAssistant;

public partial class MainWindow : Window
{
    const double OverviewBreakpoint = 1200;
    bool? overviewOverride;
    long? rootId;
    string? rootPath;
    CancellationTokenSource? cts;
    bool analyzing;
    sealed record PendingPlan(string Id, long? RootId, string? Root, Func<PlanExecution> Execute);
    sealed record PlanExecution(bool Completed, string Message, string Activity, TextBlock? Status = null,
                                Action? UpdateView = null);

    PendingPlan? pendingPlan;
    int previewContext;

    public MainWindow()
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
        UpdateOverview(Width);
        Db.Init();
        MoveJournal.Init();
        InitializeHud();
        InitializeOrganize();
        InitializeSystemMonitor();
        InitializeProcesses();
        UpdateBusyControls();
    }

    void Window_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateOverview(e.NewSize.Width);

    void Overview_Click(object sender, RoutedEventArgs e)
    {
        overviewOverride = OverviewPanel.Visibility != Visibility.Visible;
        UpdateOverview(ActualWidth);
        if (overviewOverride == true) AnimateOverviewEntrance();
    }

    void UpdateOverview(double width)
    {
        bool showOverview = overviewOverride ?? (width >= OverviewBreakpoint);
        if (!showOverview && OverviewPanel.Visibility == Visibility.Visible) StopOverviewEntrance();
        OverviewPanel.Visibility = showOverview ? Visibility.Visible : Visibility.Collapsed;
        OverviewButton.Content = showOverview ? "Hide overview" : "Show overview";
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
        if (IsBusy) return;
        var dlg = new OpenFolderDialog();
        if (dlg.ShowDialog(this) != true) return;

        ClearPlan();
        ClearFeedback();
        rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dlg.FolderName));
        rootId = Db.GetOrCreateRoot(rootPath);
        FolderText.Text = rootPath;
        InvalidateStorage();
        InvalidateBatchRows();
        RefreshRecovery();
        RunSearch();
        RefreshStats();
        UpdateBusyControls();
        if (rootId is { } id && rootPath is { } path)
            _ = RefreshHudStorageAsync(id, path);
    }

    async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (rootId == null || rootPath == null || IsBusy) return;

        ClearPlan();
        ClearFeedback();
        long id = rootId.Value;
        string path = rootPath;
        cts = new CancellationTokenSource();
        var token = cts.Token;

        CancelBtn.IsEnabled = true;
        UpdateBusyControls();
        StatusText.Text = "Scanning...";
        BrainCoreView.ProgressText = "0 files scanned";
        AddActivity("Scan started.");

        var progress = new Progress<int>(n =>
        {
            if (cts?.Token != token) return;
            StatusText.Text = $"Scanning... {n:N0} files";
            BrainCoreView.ProgressText = $"{n:N0} files scanned";
        });
        BrainState? outcome = null;
        string? toast = null;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var result = await Task.Run(() => Scanner.Scan(id, path, progress, token));
            StatusText.Text = result.Completed
                ? $"Scan done: {result.Files:N0} files, {result.Skipped:N0} skipped."
                : $"Scan cancelled after {result.Files:N0} files. Old rows kept.";
            if (result.Completed)
            {
                outcome = BrainState.Success;
                toast = $"Scan complete: {result.Files:N0} files";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Scan failed: " + ex.Message;
            outcome = BrainState.Error;
        }
        finally
        {
            cts.Dispose();
            cts = null;
            BrainCoreView.ProgressText = "";
            CancelBtn.IsEnabled = false;
            AddActivity(StatusText.Text);
            RefreshAfterAction();
            UpdateBusyControls();
            if (outcome is { } state) ShowFeedback(state, toast);
            if (rootId == id && rootPath == path)
                _ = RefreshHudStorageAsync(id, path);
        }
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => cts?.Cancel();

    async void Search_Click(object sender, RoutedEventArgs e) => await SearchFromFind();

    async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchFromFind();
    }

    async Task SearchFromFind()
    {
        if (IsBusy || rootId == null) return;
        ClearPlan();
        SetCommandWorking(true);
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            RunSearch();
            ShowFeedback(BrainState.Success);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            StatusText.Text = "Klint could not read the index. Try the search again.";
            AddActivity(StatusText.Text);
            ShowFeedback(BrainState.Error);
        }
        finally
        {
            SetCommandWorking(false);
        }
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
        if (!ReferenceEquals(e.OriginalSource, MainTabs)) return;

        ClearPlan();
        UpdateProcessMonitor();
        if (e.AddedItems.Count > 0 && e.RemovedItems.Count > 0) AnimateWorkspaceEntrance();
    }

    void UpdateMoveButtons()
    {
        if (MoveBtn == null || UndoBtn == null || Results == null) return;
        UndoBtn.IsEnabled = rootId != null && !IsBusy;
        MoveBtn.IsEnabled = UndoBtn.IsEnabled && Results.SelectedItem is FileRow;
    }

    void Move_Click(object sender, RoutedEventArgs e)
    {
        if (rootId is not { } id || rootPath is not { } path || IsBusy ||
            Results.SelectedItem is not FileRow row) return;

        ClearPlan();
        int context = previewContext;
        var dialog = new OpenFolderDialog { Title = "Choose a destination inside the active folder", InitialDirectory = path };
        if (dialog.ShowDialog(this) == true && context == previewContext)
            ReportPreview(StagePlan(() => MoveJournal.PreviewMove(id, path, row, dialog.FolderName),
                $"Move the selected file {row.Name}."));
    }

    void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (rootId is not { } id || rootPath is not { } path || IsBusy) return;
        ReportPreview(StageUndo(id, path));
    }

    void ReportPreview(bool staged)
    {
        AddTranscript(CommandStatus.Text);
        if (!staged) ShowFeedback(BrainState.Error);
    }

    bool StageUndo(long id, string path) =>
        StagePlan(() => MoveJournal.PreviewUndo(id, path), "Reverse the last completed move for this folder.", refreshAfterPreview: true);

    bool StagePlan(Func<MovePlan> preview, string reason, bool refreshAfterPreview = false)
    {
        ClearPlan();
        ClearFeedback();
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

        if (plan == null) return false;
        string operation = plan.UndoOf == null ? "Move" : "Undo";
        string recovery = plan.UndoOf == null
            ? "Use Undo last move to restore the file when its original path is free."
            : "This restores the original location. You can move the file again.";
        return ShowPlan(new PendingPlan(plan.Id, plan.RootId, plan.Root, () =>
        {
            var result = MoveJournal.Execute(plan);
            return new PlanExecution(result.Completed, result.Message,
                result.Completed ? $"{operation} completed." : result.Message);
        }), $"Review {operation.ToLowerInvariant()}", $"From  {plan.Source}\nTo    {plan.Destination}",
            $"{reason} {recovery}", $"{operation} preview ready.");
    }

    bool ShowPlan(PendingPlan plan, string title, string paths, string details, string activityMessage)
    {
        pendingPlan = plan;
        PlanTitle.Text = title;
        PlanPaths.Text = paths;
        PlanPaths.ScrollToHome();
        PlanDetails.Text = details;
        CommandStatus.Text = "Review the action, then confirm or cancel.";
        ConfirmPlanBtn.Tag = plan.Id;
        PlanCard.Visibility = Visibility.Visible;
        AnimatePlanEntrance();
        AddActivity(activityMessage);
        RefreshBrain();
        return true;
    }

    void ClearPlan(string message = "The preview expired. Review a new plan before confirming.")
    {
        previewContext++;
        if (pendingPlan == null) return;
        pendingPlan = null;
        ConfirmPlanBtn.Tag = null;
        StopPlanEntrance();
        PlanCard.Visibility = Visibility.Collapsed;
        CommandStatus.Text = message;
        RefreshBrain();
    }

    async void ConfirmPlan_Click(object sender, RoutedEventArgs e) => await ConfirmPlan(ConfirmPlanBtn.Tag as string);
    void CancelPlan_Click(object sender, RoutedEventArgs e) => CancelPlan();

    void CancelPlan()
    {
        if (pendingPlan == null)
        {
            CommandStatus.Text = "There is no preview to cancel.";
            ShowFeedback(BrainState.Error);
        }
        else
        {
            ClearPlan("Preview cancelled.");
            AddActivity(CommandStatus.Text);
        }
        AddTranscript(CommandStatus.Text);
    }

    async Task ConfirmPlan(string? displayedId)
    {
        if (IsBusy) return;
        var plan = pendingPlan;
        ClearPlan();
        if (plan == null || plan.Id != displayedId ||
            (plan.RootId != null && (plan.RootId != rootId || plan.Root != rootPath)))
        {
            CommandStatus.Text = "There is no active preview to confirm.";
            AddTranscript(CommandStatus.Text);
            ShowFeedback(BrainState.Error);
            return;
        }

        ClearFeedback();
        executing = true;
        UpdateBusyControls();
        bool completed = false;
        PlanExecution? outcome = null;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            outcome = await Task.Run(plan.Execute);
            completed = outcome.Completed;
            CommandStatus.Text = outcome.Message;
        }
        catch (IOException ex)
        {
            CommandStatus.Text = ex.Message;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            CommandStatus.Text = "Klint could not update the file journal. Check the recovery notice before retrying.";
        }
        finally
        {
            try
            {
                AddTranscript(CommandStatus.Text);
                AddActivity(outcome?.Activity ?? CommandStatus.Text);
                if (plan.RootId != null) RefreshAfterAction();
                if (outcome?.Status is { } status) status.Text = outcome.Activity;
                outcome?.UpdateView?.Invoke();
            }
            finally
            {
                executing = false;
                UpdateBusyControls();
                ShowFeedback(completed ? BrainState.Success : BrainState.Error);
            }
        }
    }

    void RefreshAfterAction()
    {
        InvalidateStorage();
        InvalidateBatchRows();
        RefreshRecovery();
        try
        {
            RunSearch(keepStatus: true);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            Results.ItemsSource = null;
            AddActivity("Search results could not be refreshed.");
        }
        RefreshStats();
    }

    void RefreshRecovery()
    {
        if (rootId is not { } id || rootPath is not { } path) return;
        var review = new List<string>();
        try
        {
            review.AddRange(MoveJournal.Recover(id, path));
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            review.Add("Move recovery could not run. Choose this folder again to retry recovery.");
        }
        try
        {
            review.AddRange(DuplicateService.Recover(id, path));
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            review.Add("Duplicate cleanup recovery could not run. Choose this folder again to retry recovery.");
        }
        RecoveryNotice.Header = $"File operations needing review ({review.Count})";
        RecoveryPaths.Text = string.Join(Environment.NewLine + Environment.NewLine, review);
        RecoveryNotice.Visibility = review.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void InvalidateStorage()
    {
        SizeTree.ItemsSource = null;
        HudStorageList.ItemsSource = null;
        HudTotalSizeText.Text = "";
        HudStorageEmptyText.Visibility = Visibility.Visible;
        StorageStatus.Text = "Click Analyze sizes to build the folder tree.";
    }

    async Task RefreshHudStorageAsync(long id, string path)
    {
        try
        {
            var result = await Task.Run(() => StorageTree.Build(id, path));
            if (rootId != id || rootPath != path) return;
            SizeTree.ItemsSource = new[] { result.Root };
            HudStorageList.ItemsSource = result.Root.Children.Take(4).ToList();
            HudTotalSizeText.Text = result.Root.Children.Count > 0 ? $"{result.Root.OnDiskText} on disk" : "";
            HudStorageEmptyText.Visibility = result.Root.Children.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        catch
        {
            // Keep HUD responsive if background tree build fails.
        }
    }

    // ---------- Storage tab ----------

    async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        if (rootId == null || rootPath == null)
        {
            StorageStatus.Text = "Choose a folder and scan it first.";
            return;
        }

        long id = rootId.Value;
        string path = rootPath;
        ClearPlan();
        ClearFeedback();
        SetAnalyzing(true);
        StorageStatus.Text = "Calculating...";

        try
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var result = await Task.Run(() => StorageTree.Build(id, path));
            SizeTree.ItemsSource = new[] { result.Root };
            HudStorageList.ItemsSource = result.Root.Children.Take(4).ToList();
            HudTotalSizeText.Text = $"{result.Root.OnDiskText} on disk";
            HudStorageEmptyText.Visibility = result.Root.Children.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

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
            AddActivity($"Size analysis finished for {result.Files:N0} files.");
            ShowFeedback(BrainState.Success);
        }
        catch (Exception ex)
        {
            StorageStatus.Text = "Analyze failed: " + ex.Message;
            AddActivity(StorageStatus.Text);
            ShowFeedback(BrainState.Error);
        }
        finally
        {
            SetAnalyzing(false);
        }
    }

    void SetAnalyzing(bool value)
    {
        analyzing = value;
        UpdateBusyControls();
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (SizeTree.SelectedItem is FolderNode node && Directory.Exists(node.FullPath))
            Process.Start("explorer.exe", $"\"{node.FullPath}\"");
    }
}
