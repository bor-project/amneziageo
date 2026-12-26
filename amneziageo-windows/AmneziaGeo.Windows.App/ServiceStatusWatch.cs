using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Watches the Windows service state.
/// </summary>
internal sealed partial class ServiceStatusWatch : IDisposable
{
    private const uint ScManagerConnect = 1;
    private const uint ServiceQueryStatus = 4;
    private const int StatusChange = 2;
    private const int StatusProcessInfo = 0;
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly StatusCallback _onChange;
    private readonly nint _service;
    private readonly nint _subscription;
    private bool _disposed;

    internal enum State : uint
    {
        Stopped = 1,
        StartPending = 2,
        Running = 4,
    }

    internal readonly record struct Snapshot(State State, uint Pid, uint Win32ExitCode, uint ServiceExitCode)
    {
        public uint RunningPid => State == ServiceStatusWatch.State.Running ? Pid : 0;
    }

    /// <summary>
    /// ctor
    /// </summary>
    public ServiceStatusWatch(string name)
    {
        _onChange = OnChange;
        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == 0)
        {
            return;
        }

        try
        {
            _service = OpenService(manager, name, ServiceQueryStatus);
        }
        finally
        {
            CloseServiceHandle(manager);
        }

        if (_service != 0 && SubscribeServiceChangeNotifications(_service, StatusChange, _onChange, 0, out var subscription) == 0)
        {
            _subscription = subscription;
        }
    }

    public Snapshot? Read()
    {
        if (_service == 0)
        {
            return null;
        }

        var size = Marshal.SizeOf<ServiceStatusProcess>();
        if (!QueryServiceStatusEx(_service, StatusProcessInfo, out var status, size, out _))
        {
            return null;
        }

        return new Snapshot(status.CurrentState, status.ProcessId, status.Win32ExitCode, status.ServiceSpecificExitCode);
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        return _changed.WaitAsync(timeout, ct);
    }

    public void Wait(TimeSpan timeout)
    {
        _changed.Wait(timeout);
    }

    public static bool OwnsPipe(SafePipeHandle pipe, uint expectedPid)
    {
        return GetNamedPipeServerProcessId(pipe, out var pid) && pid == expectedPid;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_subscription != 0)
        {
            UnsubscribeServiceChangeNotifications(_subscription);
        }

        if (_service != 0)
        {
            CloseServiceHandle(_service);
        }

        GC.KeepAlive(_onChange);
        _changed.Dispose();
    }

    private void OnChange(uint notification, nint context)
    {
        lock (_changed)
        {
            if (_changed.CurrentCount == 0)
            {
                _changed.Release();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public State CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void StatusCallback(uint notification, nint context);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenSCManager(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenService(nint manager, string name, uint access);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatusEx(
        nint service,
        int level,
        out ServiceStatusProcess status,
        int size,
        out int needed);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint service);

    [DllImport("sechost.dll", ExactSpelling = true)]
    private static extern uint SubscribeServiceChangeNotifications(
        nint service,
        int eventType,
        StatusCallback callback,
        nint context,
        out nint subscription);

    [LibraryImport("sechost.dll")]
    private static partial void UnsubscribeServiceChangeNotifications(nint subscription);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
