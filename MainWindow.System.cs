using System.Windows.Threading;

namespace PCAssistant;

public partial class MainWindow
{
    SystemSnapshot? systemSnapshot;
    readonly HashSet<string> systemAlertLatch = new();
    string[] visibleSystemAlerts = [];

    void InitializeSystemMonitor()
    {
        var stop = new CancellationTokenSource();
        var token = stop.Token;
        Closed += (_, _) =>
        {
            stop.Cancel();
            stop.Dispose();
        };
        _ = Task.Run(async () =>
        {
            var monitor = new SystemMonitor();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var snapshot = monitor.Sample();
                    await Dispatcher.InvokeAsync(() => ApplySystemSnapshot(snapshot), DispatcherPriority.Background, token);
                    await Task.Delay(TimeSpan.FromMilliseconds(1500), token);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    void ApplySystemSnapshot(SystemSnapshot snapshot)
    {
        systemSnapshot = snapshot;
        SystemMetricsText.Text = snapshot.Format();

        var alerts = new List<string>();
        if (snapshot.Ram is { } memory) UpdateSystemAlert(memory, alerts);
        foreach (var disk in snapshot.Disks) UpdateSystemAlert(disk, alerts);
        if (visibleSystemAlerts.SequenceEqual(alerts)) return;
        visibleSystemAlerts = alerts.ToArray();
        SystemAlerts.ItemsSource = visibleSystemAlerts;
    }

    void UpdateSystemAlert(CapacityUsage usage, List<string> alerts)
    {
        if (!usage.IsHigh)
        {
            systemAlertLatch.Remove(usage.Name);
            return;
        }

        string message = $"Alert: {usage.Name} usage is above 90%.";
        alerts.Add(message);
        if (systemAlertLatch.Add(usage.Name)) AddActivity(message);
    }
}
