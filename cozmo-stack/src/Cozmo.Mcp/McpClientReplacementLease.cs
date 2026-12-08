using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Cozmo.Mcp;

/// <summary>Host-only Windows stdio replacement handshake. A second launcher from the same live
/// MCP client parent, for the same robot, requests the previous supervisor to close its own worker.
/// No process enumeration/kill by name, no idle timeout and no assumptions about client pipe EOF.</summary>
internal sealed class McpClientReplacementLease : IDisposable
{
    private readonly FileStream ownership;
    private readonly EventWaitHandle replacement;
    private readonly RegisteredWaitHandle wait;
    private int disposed;

    private McpClientReplacementLease(FileStream ownership, EventWaitHandle replacement, Action superseded)
    {
        this.ownership = ownership;
        this.replacement = replacement;
        wait = ThreadPool.RegisterWaitForSingleObject(replacement, (_, _) => superseded(), null, Timeout.Infinite, true);
    }

    internal static async Task<McpClientReplacementLease?> AcquireForCurrentClientAsync(IPAddress robot, Action superseded,
        Action<string> log, CancellationToken cancellation)
    {
        // The reported /mcp lifecycle is Windows. On other platforms or when the OS won't identify
        // the parent, retain the existing EOF/supervisor behavior rather than claiming another owner.
        if (!OperatingSystem.IsWindows()) return null;
        string? parent = CurrentWindowsParentIdentity();
        if (parent is null)
        {
            log("MCP same-client replacement unavailable: live parent identity could not be established.");
            return null;
        }
        string scope = $"{Environment.UserDomainName}\\{Environment.UserName}/{parent}/{robot}";
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CozmoMcp", "client-leases");
        return await AcquireWindowsAsync(root, scope, superseded, cancellation).ConfigureAwait(false);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static async Task<McpClientReplacementLease> AcquireWindowsAsync(string root, string scope, Action superseded,
        CancellationToken cancellation, TimeSpan? takeoverGrace = null)
    {
        string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        string eventName = "Local\\CozmoMcpReplace-" + suffix;
        Directory.CreateDirectory(root);
        string lockPath = Path.Combine(root, suffix + ".lock");
        var clock = Stopwatch.StartNew();
        var limit = takeoverGrace ?? TimeSpan.FromSeconds(25); // previous 15s worker grace + stream drain, not native timing
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            FileStream? owner = null;
            try { owner = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 && clock.Elapsed < limit)
            {
                // If the predecessor is still starting, it may not have created the event yet.
                // Repeat the explicit replacement request until it releases the exclusive lease.
                if (EventWaitHandle.TryOpenExisting(eventName, out var prior))
                    using (prior) prior.Set();
                await Task.Delay(100, cancellation).ConfigureAwait(false);
                continue;
            }
            // The lock is held until the supervisor has reaped its child and finalized the journal.
            // A stale file after a process crash is harmless; the OS releases the open handle.
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var replacement = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
                try
                {
                    replacement.Reset();
                    return new McpClientReplacementLease(owner, replacement, superseded);
                }
                catch { replacement.Dispose(); throw; }
            }
            catch { owner.Dispose(); throw; }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        wait.Unregister(null);
        replacement.Dispose();
        ownership.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, ProcessId, ParentProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int informationClass,
        out ProcessBasicInformation information, int informationLength, out int returnLength);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static string? CurrentWindowsParentIdentity()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            if (NtQueryInformationProcess(self.Handle, 0, out var info, Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0)
                return null;
            using var parent = Process.GetProcessById(checked((int)info.ParentProcessId.ToInt64()));
            if (parent.HasExited || parent.StartTime > self.StartTime) return null;
            // Include start time to reject PID reuse; use only this process's real OS parent.
            return $"{parent.Id}/{parent.StartTime.ToUniversalTime().Ticks}";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or OverflowException)
        { return null; }
    }
}
