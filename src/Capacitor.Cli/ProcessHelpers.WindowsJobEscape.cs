using System.Runtime.InteropServices;

namespace Capacitor.Cli;

static partial class ProcessHelpers {
    const uint CREATE_BREAKAWAY_FROM_JOB            = 0x01000000;
    const uint PROCESS_CREATE_PROCESS               = 0x0080;
    const nint PROC_THREAD_ATTRIBUTE_PARENT_PROCESS = 0x00020000;

    const int JobInfoBasicProcessIdList       = 3;
    const int JobInfoExtendedLimitInformation = 9;

    internal const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK        = 0x00000800;
    internal const uint JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK = 0x00001000;
    internal const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE   = 0x00002000;

    /// <summary>
    /// How a detached child outlives a job that kills its members when it closes. Grok runs every hook in such a job
    /// and forbids breakaway, so a watcher its hook starts dies with the hook unless it is created under a process
    /// outside the job, whose job it joins instead.
    /// </summary>
    static (bool Breakaway, int? Adopter) PlanJobEscape() {
        try {
            if (!IsProcessInJob(GetCurrentProcess(), 0, out var inJob) || !inJob || OwnJobLimitFlags() is not { } flags) {
                return (false, null);
            }

            return JobEscapeFor(flags, () => GetParentPidWindows() is { } parent && OwnJobMembers() is { } members
                ? NearestAncestorOutside(parent, members, GetProcessInfo)
                : null);
        } catch {
            return (false, null);
        }
    }

    /// <summary>Breakaway when the job allows it, else an adopter outside it; nothing for a job that never kills.</summary>
    internal static (bool Breakaway, int? Adopter) JobEscapeFor(uint limitFlags, Func<int?> adopter) =>
        (limitFlags & JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) == 0                                       ? (false, null)
      : (limitFlags & (JOB_OBJECT_LIMIT_BREAKAWAY_OK | JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK)) != 0 ? (true, null)
      :                                                                                               (false, adopter());

    /// <summary>The first process from <paramref name="startPid"/> up that is not in the job, or null when the chain
    /// breaks first. By membership, not by name: the job's creator is the agent, whatever its executable is called.</summary>
    internal static int? NearestAncestorOutside(
            int startPid, IReadOnlySet<int> members, Func<int, (int ppid, IReadOnlyList<string> names)?> lookup, int maxHops = 16) {
        var pid = startPid;

        for (var hop = 0; hop < maxHops && pid > 4; hop++) {
            if (lookup(pid) is not { } info) return null;
            if (!members.Contains(pid)) return pid;

            pid = info.ppid;
        }

        return null;
    }

    static unsafe uint? OwnJobLimitFlags() {
        var info = default(JobObjectExtendedLimitInformation);

        return QueryInformationJobObject(0, JobInfoExtendedLimitInformation, &info, (uint)sizeof(JobObjectExtendedLimitInformation), out _)
            ? info.BasicLimitInformation.LimitFlags
            : null;
    }

    static unsafe IReadOnlySet<int>? OwnJobMembers() {
        const int capacity = 1024;
        var buffer = new byte[8 + capacity * sizeof(nuint)];

        fixed (byte* list = buffer) {
            if (!QueryInformationJobObject(0, JobInfoBasicProcessIdList, list, (uint)buffer.Length, out _)) {
                return null;
            }

            // Two DWORD counts, then the ids as ULONG_PTRs.
            var listed = ((uint*)list)[1];
            var ids    = (nuint*)(list + 8);
            var pids   = new HashSet<int>();

            for (var i = 0; i < listed && i < capacity; i++) pids.Add((int)ids[i]);

            return pids;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessInJob(nint processHandle, nint jobHandle, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryInformationJobObject(
        nint hJob, int jobObjectInformationClass, void* lpJobObjectInformation, uint cbJobObjectInformationLength, out uint lpReturnLength);

    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectBasicLimitInformation {
        public long  PerProcessUserTimeLimit;
        public long  PerJobUserTimeLimit;
        public uint  LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint  ActiveProcessLimit;
        public nuint Affinity;
        public uint  PriorityClass;
        public uint  SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectExtendedLimitInformation {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
