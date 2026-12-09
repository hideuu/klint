using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PCAssistant;

internal static class ProcessActions
{
    const uint TerminateAccess = 0x0001;
    const uint QueryLimitedInformation = 0x1000;
    const uint Synchronize = 0x00100000;
    const uint TokenQuery = 0x0008;
    const int TokenSessionId = 12;
    const int InvalidParameter = 87;
    const uint Signaled = 0;
    const uint WaitTimeout = 258;

    internal static (ProcessRow? Target, bool Completed, string Message) Inspect(int pid, ProcessRow? expected,
        bool terminate = false)
    {
        string label = expected?.Name ?? "Process";
        (ProcessRow?, bool, string) Skip() => (null, true, $"Skipped {label} (PID {pid}). The process already exited or its PID changed.");
        (ProcessRow?, bool, string) Refuse(string reason) => (null, false, $"Refused {label} (PID {pid}). {reason}");

        if (pid == Environment.ProcessId) return Refuse("Klint cannot end itself.");
        if (pid is 0 or 4) return Refuse("Windows system processes are protected.");
        if (terminate && expected?.Key.Created == null) return Refuse("The process identity could not be verified.");

        uint access = QueryLimitedInformation | Synchronize;
        using var handle = OpenProcess(terminate ? access | TerminateAccess : access, false, pid);
        if (handle.IsInvalid)
        {
            if (Marshal.GetLastWin32Error() == InvalidParameter) return Skip();
            if (terminate)
            {
                var inspected = Inspect(pid, expected);
                if (inspected.Target == null) return inspected;
            }
            return Refuse("Windows denied access to this protected or inaccessible process.");
        }

        uint state = WaitForSingleObject(handle, 0);
        if (state == Signaled) return Skip();
        if (state != WaitTimeout) return Refuse("The process state could not be verified.");

        var image = new StringBuilder(32768);
        int length = image.Capacity;
        if (!GetProcessTimes(handle, out long created, out _, out _, out _) ||
            !QueryFullProcessImageName(handle, 0, image, ref length))
            return WaitForSingleObject(handle, 0) == Signaled ? Skip() : Refuse("The process identity could not be verified.");

        string name = System.IO.Path.GetFileNameWithoutExtension(image.ToString());
        label = expected?.Name ?? name;
        var key = new ProcessKey(pid, created);
        if (expected is { } row)
        {
            if (row.Key.Created == null) return Refuse("The process identity could not be verified.");
            if (key != row.Key || !name.Equals(row.Name, StringComparison.OrdinalIgnoreCase)) return Skip();
        }

        if (!IsProcessCritical(handle, out bool critical) || critical ||
            name.ToLowerInvariant() is "system" or "registry" or "smss" or "csrss" or "wininit" or "winlogon"
                or "services" or "lsass" or "lsaiso")
            return Refuse("Windows system and critical processes are protected.");
        if (!IsCurrentUserSession(handle))
            return WaitForSingleObject(handle, 0) == Signaled ? Skip() : Refuse("Only processes in your Windows user session can be ended.");

        if (!terminate) return (new ProcessRow(key, name, null, null), true, "");
        if (!TerminateProcess(handle, 1))
            return WaitForSingleObject(handle, 0) == Signaled ? Skip() : Refuse("Windows could not end this process.");
        if (WaitForSingleObject(handle, 2000) != Signaled)
            return (null, false, $"Windows accepted the request to end {name} (PID {pid}). Its exit has not been confirmed.");
        return (null, true, $"Ended {name} (PID {pid}).");
    }

    static bool IsCurrentUserSession(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token)) return false;
        using (token)
        {
            try
            {
                using var target = new WindowsIdentity(token.DangerousGetHandle());
                using var current = WindowsIdentity.GetCurrent();
                using var app = Process.GetCurrentProcess();
                return GetTokenInformation(token, TokenSessionId, out int targetSession, sizeof(int), out _) &&
                    targetSession != 0 && targetSession == app.SessionId && current.User is { } user &&
                    target.User is { } owner && user.Equals(owner);
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or Win32Exception)
            {
                return false;
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int pid);

    [DllImport("kernel32.dll")]
    static extern bool GetProcessTimes(SafeProcessHandle handle, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle handle, int flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll")]
    static extern bool IsProcessCritical(SafeProcessHandle handle, out bool critical);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    static extern bool TerminateProcess(SafeProcessHandle handle, uint exitCode);

    [DllImport("advapi32.dll")]
    static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll")]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out int value,
        int length, out int returnedLength);
}
