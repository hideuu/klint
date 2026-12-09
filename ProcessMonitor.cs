using System.ComponentModel;
using System.Diagnostics;

namespace PCAssistant;

internal readonly record struct ProcessKey(int Pid, long? Created);

internal sealed record ProcessRow(ProcessKey Key, string Name, double? Cpu, long? Ram)
{
    public int Pid => Key.Pid;
}

internal sealed class ProcessMonitor
{
    Dictionary<ProcessKey, (TimeSpan Time, long Stamp)> previous = new();

    internal List<ProcessRow> Sample()
    {
        var current = new Dictionary<ProcessKey, (TimeSpan Time, long Stamp)>();
        var rows = new List<ProcessRow>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                int pid = process.Id;
                string? name = Read(() => process.ProcessName);
                if (name == null) continue;

                var key = new ProcessKey(pid, ReadValue(() => process.StartTime.ToFileTimeUtc()));
                long? ram = ReadValue(() => process.WorkingSet64);
                double? cpu = null;
                if (key.Created != null && ReadValue(() => process.TotalProcessorTime) is { } time)
                {
                    long stamp = Stopwatch.GetTimestamp();
                    current[key] = (time, stamp);
                    if (previous.TryGetValue(key, out var prior))
                    {
                        var elapsed = Stopwatch.GetElapsedTime(prior.Stamp, stamp);
                        if (elapsed > TimeSpan.Zero && time >= prior.Time)
                            cpu = Math.Clamp((time - prior.Time) / elapsed / Environment.ProcessorCount, 0, 1);
                    }
                }
                rows.Add(new ProcessRow(key, name, cpu, ram));
            }
        }
        previous = current;
        return rows;
    }

    static string? Read(Func<string> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return null; }
    }

    static T? ReadValue<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return null; }
    }
}
