using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace PCAssistant;

public partial class MainWindow
{
    CancellationTokenSource? processSampling;
    List<ProcessRow> processRows = [];

    void InitializeProcesses()
    {
        Closed += (_, _) => processSampling?.Cancel();
        UpdateProcessMonitor();
    }

    void OpenProcesses()
    {
        NavProcesses.IsChecked = true;
        MainTabs.SelectedItem = ProcessesTab;
        CenterTitleText.Text = "Processes";
    }

    async void UpdateProcessMonitor()
    {
        if (ProcessesTab == null || MainTabs == null) return;
        if (MainTabs.SelectedItem != ProcessesTab)
        {
            processSampling?.Cancel();
            processSampling = null;
            return;
        }
        if (processSampling != null) return;

        using var stop = new CancellationTokenSource();
        processSampling = stop;
        var monitor = new ProcessMonitor();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var rows = await Task.Run(monitor.Sample, stop.Token);
                if (stop.IsCancellationRequested) break;
                processRows = rows;
                RefreshProcessRows();
                await Task.Delay(1500, stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Win32Exception)
        {
            CommandStatus.Text = "Windows could not list running processes. Reopen Processes to retry.";
        }
        finally
        {
            if (ReferenceEquals(processSampling, stop)) processSampling = null;
        }
    }

    bool ShowProcesses(StorageCommand command)
    {
        ProcessFilter.Text = command.Argument;
        if (command.SortBy != null)
        {
            SelectProcessSort(command.SortBy);
            ProcessDescending.IsChecked = command.SortBy is "cpu" or "ram";
        }
        OpenProcesses();
        CommandStatus.Text = "Showing running processes.";
        return true;
    }

    void SelectProcessSort(string property)
    {
        ProcessSort.SelectedItem = ProcessSort.Items.Cast<ComboBoxItem>()
            .First(item => ((string)item.Tag).Equals(property, StringComparison.OrdinalIgnoreCase));
    }

    void RefreshProcessRows()
    {
        if (ProcessGrid == null || ProcessSort?.SelectedItem is not ComboBoxItem { Tag: string property } ||
            ProcessFilter == null) return;

        var selected = (ProcessGrid.SelectedItem as ProcessRow)?.Key;
        string filter = ProcessFilter.Text.Trim();
        var direction = ProcessDescending?.IsChecked == true ? ListSortDirection.Descending : ListSortDirection.Ascending;
        bool numericFilter = int.TryParse(filter, out int pid);
        var filtered = processRows.Where(row => numericFilter
            ? row.Pid == pid
            : row.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
        bool descending = direction == ListSortDirection.Descending;
        var ordered = (property, descending) switch
        {
            (nameof(ProcessRow.Pid), false) => filtered.OrderBy(row => row.Pid),
            (nameof(ProcessRow.Pid), true) => filtered.OrderByDescending(row => row.Pid),
            (nameof(ProcessRow.Cpu), false) => filtered.OrderBy(row => row.Cpu),
            (nameof(ProcessRow.Cpu), true) => filtered.OrderByDescending(row => row.Cpu),
            (nameof(ProcessRow.Ram), false) => filtered.OrderBy(row => row.Ram),
            (nameof(ProcessRow.Ram), true) => filtered.OrderByDescending(row => row.Ram),
            (_, false) => filtered.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
            (_, true) => filtered.OrderByDescending(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        var sorted = ordered.ThenBy(row => row.Pid).ToArray();
        ProcessGrid.ItemsSource = sorted;
        if (selected is { Created: not null } key)
            ProcessGrid.SelectedItem = sorted.FirstOrDefault(row => row.Key == key);
        foreach (var column in ProcessGrid.Columns)
            column.SortDirection = column.SortMemberPath == property ? direction : null;
    }

    void ProcessFilter_Changed(object sender, TextChangedEventArgs e) => RefreshProcessRows();
    void ProcessSort_Changed(object sender, SelectionChangedEventArgs e) => RefreshProcessRows();
    void ProcessDirection_Changed(object sender, RoutedEventArgs e) => RefreshProcessRows();
    void ProcessGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateProcessControls();

    void ProcessGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        bool same = (ProcessSort.SelectedItem as ComboBoxItem)?.Tag as string == e.Column.SortMemberPath;
        ProcessDescending.IsChecked = same && ProcessDescending.IsChecked != true;
        SelectProcessSort(e.Column.SortMemberPath);
    }

    void UpdateProcessControls()
    {
        if (EndProcessBtn != null) EndProcessBtn.IsEnabled = !IsBusy && ProcessGrid?.SelectedItem is ProcessRow;
    }

    async void EndProcess_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || ProcessGrid.SelectedItem is not ProcessRow row) return;
        SetCommandWorking(true);
        try { ReportPreview(await StageProcessEnd(row.Pid, row)); }
        finally { SetCommandWorking(false); }
    }

    async Task<bool> StageProcessEnd(int pid, ProcessRow? expected)
    {
        ClearPlan();
        int context = previewContext;
        var preview = await Task.Run(() => ProcessActions.Inspect(pid, expected));
        if (context != previewContext)
        {
            CommandStatus.Text = "The workspace changed. Review the process again.";
            return false;
        }
        if (preview.Target is not { } target)
        {
            CommandStatus.Text = preview.Message;
            if (preview.Completed) AddActivity(preview.Message);
            return preview.Completed;
        }
        return ShowPlan(new PendingPlan(Guid.NewGuid().ToString("N"), null, null, () =>
        {
            var result = ProcessActions.Inspect(pid, target, terminate: true);
            return new PlanExecution(result.Completed, result.Message, result.Message);
        }), "Review end process", $"{target.Name} (PID {pid})", "Unsaved data may be lost.",
            $"End process preview ready for {target.Name} (PID {pid}).");
    }
}
