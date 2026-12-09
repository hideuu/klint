using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using PCAssistant.Controls;

namespace PCAssistant;

public partial class MainWindow
{
    sealed record TranscriptEntry(string Message, bool IsUser, IReadOnlyList<FileRow>? Files = null)
    {
        public bool HasFiles => Files is { Count: > 0 };
    }

    const int HistoryLimit = 50;
    readonly ObservableCollection<TranscriptEntry> transcript = new();
    readonly ObservableCollection<string> activity = new();
    readonly ObservableCollection<string> recentItems = new();
    readonly List<string> commandHistory = new();
    readonly TranslateTransform workspaceOffset = new();
    int historyPosition;
    string historyDraft = "";
    int feedbackVersion;
    BrainState? feedback;
    bool commandWorking;
    bool executing;
    bool typing;

    bool IsBusy => cts != null || analyzing || commandWorking || executing;

    void InitializeHud()
    {
        TranscriptList.ItemsSource = transcript;
        ActivityList.ItemsSource = activity;
        RecentList.ItemsSource = recentItems;
        Deactivated += (_, _) => StopHudMotion();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) StopHudMotion();
        };
        ReduceMotionToggle.Checked += (_, _) => StopHudMotion();
        ToastText.IsVisibleChanged += (_, _) =>
        {
            if (!ToastText.IsVisible) StopToastEntrance();
        };
        SystemParameters.StaticPropertyChanged += HudSystemParametersChanged;
        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(this);
        ThemeManager.ThemeChanged += RefreshThemeLabel;
        Closed += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= HudSystemParametersChanged;
            ThemeManager.ThemeChanged -= RefreshThemeLabel;
        };
        RefreshThemeLabel();
        RefreshStats();
        RefreshBrain();
    }

    void RefreshThemeLabel() => ThemeToggleText.Text = ThemeManager.DisplayLabel;

    void ThemeToggle_Click(object sender, RoutedEventArgs e) => ThemeManager.CycleMode();

    void InlineTable_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: FileRow row } && Results.Items.Contains(row))
            Results.SelectedItem = row;
    }

    void InlineTable_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: FileRow row } && File.Exists(row.FullPath))
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{row.FullPath}\"");
    }

    bool CanAnimateHud => IsActive && WindowState != WindowState.Minimized &&
        ReduceMotionToggle.IsChecked != true && SystemParameters.ClientAreaAnimation;

    void HudSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            Dispatcher.InvokeAsync(() =>
            {
                if (!CanAnimateHud) StopHudMotion();
            });
    }

    void AnimateWorkspaceEntrance()
    {
        if (!CanAnimateHud || !MainTabs.IsLoaded ||
            MainTabs.Template.FindName("PART_SelectedContentHost", MainTabs) is not ContentPresenter content) return;

        content.RenderTransform = workspaceOffset;
        AnimateOffset(workspaceOffset, TranslateTransform.YProperty, 7, 180);
    }

    void AnimateOverviewEntrance()
    {
        if (CanAnimateHud && OverviewPanel.IsVisible)
            AnimateOffset(OverviewOffset, TranslateTransform.XProperty, 10, 190);
    }

    void AnimatePlanEntrance()
    {
        if (CanAnimateHud && PlanCard.IsVisible)
            AnimateOffset(PlanCardOffset, TranslateTransform.YProperty, 9, 160);
    }

    static void AnimateOffset(TranslateTransform offset, DependencyProperty axis, double distance, int duration)
    {
        offset.BeginAnimation(axis,
            new DoubleAnimation(distance, 0, TimeSpan.FromMilliseconds(duration))
            {
                DecelerationRatio = 0.8,
                FillBehavior = FillBehavior.Stop
            });
    }

    void StopPlanEntrance() => PlanCardOffset.BeginAnimation(TranslateTransform.YProperty, null);
    void StopOverviewEntrance() => OverviewOffset.BeginAnimation(TranslateTransform.XProperty, null);
    void StopToastEntrance() => ToastOffset.BeginAnimation(TranslateTransform.YProperty, null);

    void StopHudMotion()
    {
        workspaceOffset.BeginAnimation(TranslateTransform.YProperty, null);
        StopOverviewEntrance();
        StopPlanEntrance();
        StopToastEntrance();
    }

    void RefreshBrain()
    {
        if (BrainCoreView == null) return;
        BrainCoreView.State = executing ? BrainState.Executing
            : cts != null ? BrainState.Scanning
            : analyzing || commandWorking ? BrainState.Thinking
            : pendingPlan != null ? BrainState.AwaitingConfirmation
            : feedback ?? (typing ? BrainState.Typing : BrainState.Idle);
    }

    void ClearFeedback()
    {
        feedbackVersion++;
        feedback = null;
        ToastText.Text = "";
    }

    async void ShowFeedback(BrainState state, string? toast = null)
    {
        int version = ++feedbackVersion;
        feedback = state;
        typing = false;
        ToastText.Text = toast ?? "";
        if (CanAnimateHud && ToastText.IsVisible && !string.IsNullOrWhiteSpace(toast))
            AnimateOffset(ToastOffset, TranslateTransform.YProperty, -4, 140);
        RefreshBrain();
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (version != feedbackVersion) return;
        ClearFeedback();
        RefreshBrain();
    }

    void AddTranscript(string message, bool isUser = false, IReadOnlyList<FileRow>? files = null)
    {
        if (transcript.Count == HistoryLimit) transcript.RemoveAt(0);
        var entry = new TranscriptEntry(message, isUser, files);
        transcript.Add(entry);
        TranscriptList.ScrollIntoView(entry);
    }

    void Transcript_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroll || e.ViewportHeightChange >= 0)
            return;

        double oldOffset = e.VerticalOffset - e.VerticalChange;
        double oldViewport = e.ViewportHeight - e.ViewportHeightChange;
        double oldExtent = e.ExtentHeight - e.ExtentHeightChange;
        if (oldOffset + oldViewport >= oldExtent - 0.5)
            scroll.ScrollToBottom();
    }

    void AddActivity(string message)
    {
        if (activity.Count == HistoryLimit) activity.RemoveAt(0);
        string entry = $"{DateTime.Now:HH:mm:ss}  {message}";
        activity.Add(entry);
        ActivityList.ScrollIntoView(entry);
    }

    void SetCommandWorking(bool value)
    {
        commandWorking = value;
        if (value) ClearFeedback();
        UpdateBusyControls();
    }

    void UpdateBusyControls()
    {
        ScanBtn.IsEnabled = rootId != null && !IsBusy;
        ChooseBtn.IsEnabled = !IsBusy;
        AnalyzeBtn.IsEnabled = !IsBusy;
        CommandRunBtn.IsEnabled = !IsBusy;
        UpdateMoveButtons();
        UpdateBatchControls();
        UpdateProcessControls();
        UpdateJunkControls();
        RefreshBrain();
    }

    void RefreshStats()
    {
        IndexedFilesText.Text = "—";
        SkippedItemsText.Text = "—";
        LastScanText.Text = "—";
        LastScanText.ToolTip = null;
        DiskLabelText.Text = "DISK";
        DiskUsageText.Text = "—";
        DiskUsageRing.Data = null;
        HudSkippedNote.Text = "";
        if (rootId is not { } id || rootPath is not { } path) return;

        try
        {
            IndexedFilesText.Text = Db.CountIndexedFiles(id).ToString("N0");
            var info = Db.GetScanInfo(id);
            if (info.LastScanLocal is { } lastScan)
            {
                SkippedItemsText.Text = info.Skipped.ToString("N0");
                LastScanText.Text = $"{lastScan:HH:mm}" + (info.Completed ? "" : "*");
                LastScanText.ToolTip = $"{lastScan:g}" + (info.Completed ? "" : " (cancelled)");
                HudSkippedNote.Text = info.Skipped > 0
                    ? $"{info.Skipped:N0} items were skipped (no access or cloud-only) and are not counted."
                    : "";
            }
        }
        catch (SqliteException)
        {
            AddActivity("Scan statistics unavailable.");
        }

        string? volume = Path.GetPathRoot(path);
        if (volume is not { Length: 3 } || volume[1] != ':') return;
        try
        {
            var drive = new DriveInfo(volume);
            if (drive.DriveType is DriveType.Network or DriveType.NoRootDirectory || !drive.IsReady) return;
            long total = drive.TotalSize;
            if (total <= 0) return;
            double used = Math.Clamp((double)(total - drive.TotalFreeSpace) / total, 0, 1);
            DiskLabelText.Text = $"DISK {volume[..2]}";
            DiskUsageText.Text = $"{used:P0}";
            DiskUsageRing.Data = MakeDiskArc(used);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Drive usage may be unavailable when a removable drive is disconnected.
        }
    }

    static Geometry? MakeDiskArc(double fraction)
    {
        if (fraction <= 0) return null;
        if (fraction >= 1) return new EllipseGeometry(new Point(18, 18), 15, 15);

        double angle = fraction * 2 * Math.PI;
        var endpoint = new Point(18 + 15 * Math.Sin(angle), 18 - 15 * Math.Cos(angle));
        var arc = new ArcSegment(endpoint, new Size(15, 15), 0, fraction > 0.5, SweepDirection.Clockwise, true);
        return new PathGeometry(new[] { new PathFigure(new Point(18, 3), new[] { arc }, false) });
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.K or Key.Z or Key.T)
        {
            e.Handled = true;
            if (e.Key == Key.Z) FillCommand("undo");
            else if (e.Key == Key.T) ThemeManager.CycleMode();
            else CommandBox.Focus();
        }
        else if (e.Key == Key.Escape && (pendingPlan != null || CommandBox.Text.Length > 0))
        {
            e.Handled = true;
            CommandBox.Clear();
            historyPosition = commandHistory.Count;
            if (pendingPlan != null) CancelPlan();
            typing = false;
            RefreshBrain();
        }
    }

    void CommandSuggestion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text }) FillCommand(text);
    }

    void FillCommand(string text)
    {
        historyPosition = commandHistory.Count;
        CommandBox.Text = text;
        CommandBox.Focus();
        CommandBox.CaretIndex = CommandBox.Text.Length;
    }

    void CommandBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (BrainCoreView == null || ToastText == null || !CommandBox.IsKeyboardFocusWithin) return;
        ClearFeedback();
        typing = true;
        RefreshBrain();
    }

    void CommandBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        typing = true;
        RefreshBrain();
    }

    void CommandBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        typing = false;
        RefreshBrain();
    }

    void RememberCommand(string text)
    {
        if (commandHistory.Count == HistoryLimit) commandHistory.RemoveAt(0);
        commandHistory.Add(text);
        historyPosition = commandHistory.Count;

        recentItems.Remove(text);
        recentItems.Insert(0, text);
        while (recentItems.Count > 5) recentItems.RemoveAt(recentItems.Count - 1);
        RecentEmptyText.Visibility = Visibility.Collapsed;
    }

    void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag }) return;
        switch (tag)
        {
            case "Find":
                MainTabs.SelectedItem = FindTab;
                CenterTitleText.Text = "Find";
                break;
            case "Storage":
                MainTabs.SelectedItem = StorageTab;
                CenterTitleText.Text = "Storage";
                break;
            case "Organize":
                MainTabs.SelectedItem = OrganizeTab;
                CenterTitleText.Text = "Organize";
                break;
            case "Duplicates":
                MainTabs.SelectedItem = DuplicatesTab;
                CenterTitleText.Text = "Duplicates";
                break;
            case "System":
                MainTabs.SelectedItem = SystemTab;
                CenterTitleText.Text = "System";
                break;
            case "Processes":
                OpenProcesses();
                break;
            case "Junk":
                OpenJunk();
                break;
            case "History":
                MainTabs.SelectedItem = HistoryTab;
                CenterTitleText.Text = "History";
                RefreshJunkHistory();
                break;
            default:
                MainTabs.SelectedItem = ChatTab;
                CenterTitleText.Text = transcript.Count > 0 ? transcript[^1].Message.Split('\n')[0] : "klint";
                if (CenterTitleText.Text.Length > 48) CenterTitleText.Text = "klint";
                break;
        }
    }

    void RecentItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string text }) return;
        NavChat.IsChecked = true;
        MainTabs.SelectedItem = ChatTab;
        FillCommand(text);
    }

    void RecallCommand(int direction)
    {
        if (commandHistory.Count == 0) return;
        if (direction < 0 && historyPosition == commandHistory.Count) historyDraft = CommandBox.Text;
        historyPosition = Math.Clamp(historyPosition + direction, 0, commandHistory.Count);
        CommandBox.Text = historyPosition == commandHistory.Count ? historyDraft : commandHistory[historyPosition];
        CommandBox.CaretIndex = CommandBox.Text.Length;
    }
}
