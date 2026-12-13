using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UniversalVideoDownloader.Infrastructure.ProcessManagement;

public enum JobObjectProtectionState
{
    Active,
    Degraded,
    Disposed
}

public enum JobObjectFailurePolicy
{
    /// <summary>
    /// Logs a sanitized Win32 diagnostic warning and engages managed fallback process-tree supervision.
    /// </summary>
    FallbackWithWarning,

    /// <summary>
    /// Terminates and rejects child processes that cannot be placed under kernel Job Object supervision.
    /// </summary>
    RejectUnsupervised
}

public sealed record JobObjectAssignmentResult(
    bool Succeeded,
    bool IsDegraded,
    int Win32ErrorCode,
    string Stage);

internal interface IWindowsJobObjectNative
{
    IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);
    bool SetExtendedLimitInformation(IntPtr hJob, uint limitFlags);
    bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);
    bool CloseHandle(IntPtr hObject);
    int GetLastWin32Error();
}

/// <summary>
/// Wraps a Windows Job Object configured with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> so
/// child processes terminate when the host closes or crashes, while verifying every Win32 return
/// value and exposing explicit degraded-state diagnostics when OS restrictions refuse Job Objects (BUG-038).
/// </summary>
public sealed class WindowsJobObject : IDisposable
{
    private readonly IWindowsJobObjectNative _native;
    private IntPtr _handle;
    private bool _disposed;

    public JobObjectProtectionState ProtectionState { get; private set; }
    public bool IsActive => !_disposed && ProtectionState == JobObjectProtectionState.Active && _handle != IntPtr.Zero;
    public int InitWin32ErrorCode { get; }
    public string? InitFailureStage { get; }

    public WindowsJobObject()
        : this(Win32JobObjectNative.Instance)
    {
    }

    internal WindowsJobObject(IWindowsJobObjectNative native)
    {
        _native = native;
        _handle = _native.CreateJobObject(IntPtr.Zero, null);
        if (_handle == IntPtr.Zero)
        {
            InitWin32ErrorCode = _native.GetLastWin32Error();
            InitFailureStage = "CreateJobObject";
            ProtectionState = JobObjectProtectionState.Degraded;
            return;
        }

        if (!_native.SetExtendedLimitInformation(_handle, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE))
        {
            InitWin32ErrorCode = _native.GetLastWin32Error();
            InitFailureStage = "SetInformationJobObject";
            ProtectionState = JobObjectProtectionState.Degraded;
            _native.CloseHandle(_handle);
            _handle = IntPtr.Zero;
            return;
        }

        ProtectionState = JobObjectProtectionState.Active;
    }

    public JobObjectAssignmentResult AssignProcess(Process process)
    {
        if (_disposed)
            return new JobObjectAssignmentResult(false, IsDegraded: true, Win32ErrorCode: 0, Stage: "Disposed");

        if (!IsActive)
            return new JobObjectAssignmentResult(false, IsDegraded: true, Win32ErrorCode: InitWin32ErrorCode, Stage: InitFailureStage ?? "JobNotActive");

        try
        {
            if (_native.AssignProcessToJobObject(_handle, process.Handle))
                return new JobObjectAssignmentResult(true, IsDegraded: false, Win32ErrorCode: 0, Stage: "Assigned");

            var err = _native.GetLastWin32Error();
            return new JobObjectAssignmentResult(false, IsDegraded: true, Win32ErrorCode: err, Stage: "AssignProcessToJobObject");
        }
        catch (InvalidOperationException)
        {
            // Child exited before assignment completed
            return new JobObjectAssignmentResult(false, IsDegraded: true, Win32ErrorCode: 0, Stage: "ProcessAlreadyExited");
        }
        catch
        {
            var err = _native.GetLastWin32Error();
            return new JobObjectAssignmentResult(false, IsDegraded: true, Win32ErrorCode: err, Stage: "ProcessHandleError");
        }
    }

    public bool TryAssignProcess(Process process) => AssignProcess(process).Succeeded;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ProtectionState = JobObjectProtectionState.Disposed;
        if (_handle != IntPtr.Zero)
        {
            _native.CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const int JobObjectExtendedLimitInformation = 9;

    private sealed class Win32JobObjectNative : IWindowsJobObjectNative
    {
        public static readonly Win32JobObjectNative Instance = new();

        public IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName) =>
            NativeCreateJobObject(lpJobAttributes, lpName);

        public bool SetExtendedLimitInformation(IntPtr hJob, uint limitFlags)
        {
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = limitFlags
                }
            };

            var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var ptr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                return NativeSetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ptr, (uint)length);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        public bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess) =>
            NativeAssignProcessToJobObject(hJob, hProcess);

        public bool CloseHandle(IntPtr hObject) =>
            NativeCloseHandle(hObject);

        public int GetLastWin32Error() =>
            Marshal.GetLastWin32Error();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr NativeCreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
    private static extern bool NativeSetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", EntryPoint = "AssignProcessToJobObject", SetLastError = true)]
    private static extern bool NativeAssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    private static extern bool NativeCloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
