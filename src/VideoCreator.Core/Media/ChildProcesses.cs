using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VideoCreator.Media;

/// <summary>
/// Ties helper processes (ffmpeg, audio repair, slide converters, super-resolution) to the app's lifetime.
/// On Windows each child is assigned to one Job Object with KILL_ON_JOB_CLOSE, so a crash or forced kill of the app
/// also ends every child instead of leaving it running unseen. The app itself is never placed in the job, so the
/// browser and Explorer windows it opens are unaffected. Elsewhere this is a no-op.
/// </summary>
public static class ChildProcesses
{
    static readonly Lazy<nint> Job = new(CreateJob);

    /// <summary>True when children are bound to the app's lifetime (Windows, Job Object created).</summary>
    public static bool Enabled => OperatingSystem.IsWindows() && Job.Value != 0;

    /// <summary>Starts the process and binds it to the app's lifetime; returns null when it did not start.</summary>
    public static Process? Start(ProcessStartInfo psi)
    {
        var p = Process.Start(psi);
        if (p != null) Track(p);
        return p;
    }

    /// <summary>Binds an already started child to the app's lifetime. Failure is harmless: the child just isn't tracked.</summary>
    public static bool Track(Process p)
    {
        if (!OperatingSystem.IsWindows() || Job.Value == 0) return false;
        try { return AssignProcessToJobObject(Job.Value, p.Handle); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    static nint CreateJob()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var job = CreateJobObjectW(0, null);
        if (job == 0) return 0;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION { BasicLimitInformation = { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE } };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            CloseHandle(job);
            return 0;
        }
        // The handle is deliberately never closed: the OS closes it when the app exits for any reason, which kills the children.
        return job;
    }

    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    const int JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern nint CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(nint job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);
}
