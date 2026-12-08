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

    void RunSearch(bool keepStatus = false)
    {
        if (rootId == null || rootPath == null) return;

        var exts = Filters[Math.Max(0, FilterBox.SelectedIndex)];
        var rows = Db.Search(rootId.Value, rootPath, SearchBox.Text.Trim(), exts);
        Results.ItemsSource = rows;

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

    void Results_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateMoveButtons();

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

        var dialog = new OpenFolderDialog { Title = "Choose a destination inside the active folder", InitialDirectory = path };
        if (dialog.ShowDialog(this) == true)
            PreviewAndExecute(() => MoveJournal.PreviewMove(id, path, row, dialog.FolderName));
    }

    void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (rootId is not { } id || rootPath is not { } path || cts != null || analyzing) return;
        PreviewAndExecute(() => MoveJournal.PreviewUndo(id, path), refreshAfterPreview: true);
    }

    void PreviewAndExecute(Func<MovePlan> preview, bool refreshAfterPreview = false)
    {
        bool attempted = false;
        try
        {
            var plan = preview();
            if (!ConfirmMove(plan)) return;
            attempted = true;
            StatusText.Text = MoveJournal.Execute(plan);
        }
        catch (IOException ex)
        {
            StatusText.Text = ex.Message;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            StatusText.Text = "Klint could not update the move journal. Check the recovery notice before retrying.";
        }
        finally
        {
            if (attempted || refreshAfterPreview)
            {
                InvalidateStorage();
                RefreshRecovery();
                RunSearch(keepStatus: true);
            }
        }
    }

    bool ConfirmMove(MovePlan plan)
    {
        var paths = new TextBox
        {
            Text = $"From{Environment.NewLine}{plan.Source}{Environment.NewLine}{Environment.NewLine}To{Environment.NewLine}{plan.Destination}",
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 210,
            Padding = new Thickness(8)
        };
        var recovery = new TextBlock
        {
            Text = plan.UndoOf == null
                ? "Use Undo last move to restore the file when its original path is free."
                : "This restores the file to its original location. Move selected can move it again.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 12)
        };
        var confirm = new Button { Content = "Confirm", Padding = new Thickness(12, 4, 12, 4) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = confirm.Padding, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        var content = new StackPanel { Margin = new Thickness(16) };
        content.Children.Add(paths);
        content.Children.Add(recovery);
        content.Children.Add(buttons);
        var dialog = new Window
        {
            Title = plan.UndoOf == null ? "Confirm move" : "Confirm undo",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 540,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Content = content
        };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog.ShowDialog() == true;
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
        analyzing = true;
        ScanBtn.IsEnabled = false;
        ChooseBtn.IsEnabled = false;
        AnalyzeBtn.IsEnabled = false;
        UpdateMoveButtons();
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
            analyzing = false;
            ScanBtn.IsEnabled = true;
            ChooseBtn.IsEnabled = true;
            AnalyzeBtn.IsEnabled = true;
            UpdateMoveButtons();
        }
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (SizeTree.SelectedItem is FolderNode node && Directory.Exists(node.FullPath))
            Process.Start("explorer.exe", $"\"{node.FullPath}\"");
    }
}
