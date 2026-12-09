using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace PCAssistant;

internal readonly record struct CapacityUsage(string Name, long Used, long Total)
{
    internal bool IsHigh => (decimal)Used / Total > 0.90m;

    internal string Format() =>
        $"{Name}: {(double)Used / Total:P1} used ({FileRow.FormatSize(Used)} of {FileRow.FormatSize(Total)})";
}

internal sealed record SystemSnapshot(string Cpu, CapacityUsage? Ram, ImmutableArray<CapacityUsage> Disks,
    string Network, string Os, string Processor, TimeSpan Uptime)
{
    internal string Format(string category = "system")
    {
        string cpu = $"CPU: {Cpu}";
        string ram = Ram?.Format() ?? "RAM: unavailable";
        string disk = Disks.IsEmpty ? "Disk: unavailable" : string.Join('\n', Disks.Select(drive => drive.Format()));
        string network = $"Network: {Network}";
        return category switch
        {
            "cpu" => cpu,
            "ram" => ram,
            "disk" => disk,
            "network" => network,
            _ => $"{cpu}\n{ram}\n{disk}\n{network}\nOS: {Os}\nProcessor: {Processor}\nUptime: {Uptime:d' d 'hh' h 'mm' m 'ss' s'}"
        };
    }
}

internal sealed class SystemMonitor
{
    readonly record struct CpuTimes(ulong Idle, ulong Kernel, ulong User);
    readonly record struct Traffic(long Received, long Sent);

    CpuTimes? previousCpu;
    Dictionary<string, Traffic> previousTraffic = new();
    long previousNetworkTime;
    readonly string os = $"Windows build {Environment.OSVersion.Version.Build} ({RuntimeInformation.OSArchitecture})";
    readonly string processor = ReadProcessor();

    internal SystemSnapshot Sample() => new(ReadCpu(), ReadRam(), ReadDisks(), ReadNetwork(), os, processor,
        TimeSpan.FromMilliseconds(Environment.TickCount64));

    string ReadCpu()
    {
        CpuTimes? previous = previousCpu;
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            previousCpu = null;
            return "unavailable";
        }

        previousCpu = new CpuTimes(idle, kernel, user);
        if (previous is not { } last || idle < last.Idle || kernel < last.Kernel || user < last.User)
            return "measuring…";

        // Windows includes idle time in the kernel total.
        double elapsed = (kernel - last.Kernel) + (double)(user - last.User);
        return elapsed > 0 ? $"{Math.Clamp(1 - (idle - last.Idle) / elapsed, 0, 1):P1}" : "measuring…";
    }

    static CapacityUsage? ReadRam()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory) || memory.TotalPhysical == 0) return null;
        ulong used = memory.TotalPhysical - Math.Min(memory.AvailablePhysical, memory.TotalPhysical);
        return new CapacityUsage("RAM", (long)used, (long)memory.TotalPhysical);
    }

    static ImmutableArray<CapacityUsage> ReadDisks()
    {
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (IOException) { return []; }

        var result = ImmutableArray.CreateBuilder<CapacityUsage>();
        foreach (var drive in drives)
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                long total = drive.TotalSize;
                if (total > 0)
                    result.Add(new CapacityUsage($"Disk ({drive.Name[..2]})", Math.Clamp(total - drive.TotalFreeSpace, 0, total), total));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A volume can disappear between checking readiness and reading capacity.
            }
        }
        return result.ToImmutable();
    }

    string ReadNetwork()
    {
        var current = new Dictionary<string, Traffic>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                try
                {
                    var stats = adapter.GetIPStatistics();
                    current[adapter.Id] = new Traffic(stats.BytesReceived, stats.BytesSent);
                }
                catch (NetworkInformationException) { }
            }
        }
        catch (NetworkInformationException) { }

        long now = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(previousNetworkTime, now).TotalSeconds;
        double received = 0, sent = 0;
        bool measured = false;
        foreach (var (id, traffic) in current)
        {
            if (!previousTraffic.TryGetValue(id, out var last) || traffic.Received < last.Received || traffic.Sent < last.Sent)
                continue;
            measured = true;
            received += traffic.Received - last.Received;
            sent += traffic.Sent - last.Sent;
        }
        previousTraffic = current;
        previousNetworkTime = now;

        if (current.Count == 0) return "unavailable";
        return measured && seconds > 0
            ? $"{FileRow.FormatSize((long)(received / seconds))}/s down · {FileRow.FormatSize((long)(sent / seconds))}/s up"
            : "measuring…";
    }

    static string ReadProcessor()
    {
        string? name = null;
        try
        {
            name = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "ProcessorNameString", null) as string;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { }

        return $"{(string.IsNullOrWhiteSpace(name) ? "Unknown processor" : name.Trim())} · {Environment.ProcessorCount:N0} logical processors";
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus
    {
        internal uint Length, MemoryLoad;
        internal ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
        internal ulong TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
}
