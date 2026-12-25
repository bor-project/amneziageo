using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class GatewayAdapter : IDisposable
{
    internal const string Library = "AmneziaGeo.Gateway.dll";
    private const int Udp = 17;

    private readonly Lock _gate = new();
    private readonly Dictionary<ulong, Task> _flows = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly GatewayDatagramGuard? _guard;
    private readonly ILogger _logger;
    private readonly int _proxyPort;
    private readonly bool _named;
    private ulong _native;
    private GCHandle _context;
    private bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    private GatewayAdapter(int proxyPort, bool named, GatewayDatagramGuard? guard, ILogger logger)
    {
        _proxyPort = proxyPort;
        _named = named;
        _guard = guard;
        _logger = logger;
    }

    internal static GatewayAdapter Start(
        string name,
        string address,
        string routes,
        string excluded,
        int mtu,
        int proxyPort,
        bool named,
        GatewayDatagramGuard? guard,
        ILogger logger)
    {
        var adapter = new GatewayAdapter(proxyPort, named, guard, logger);
        try
        {
            adapter.StartNative(name, address, routes, excluded, mtu);
            return adapter;
        }
        catch
        {
            adapter.Dispose();
            throw;
        }
    }

    private unsafe void StartNative(string name, string address, string routes, string excluded, int mtu)
    {
        _context = GCHandle.Alloc(this);
        var context = GCHandle.ToIntPtr(_context);
        _native = NativeStart(name, address, routes, excluded, mtu, context, &Accept, &Open, &Log);
        if (_native == 0)
        {
            throw new InvalidOperationException($"Could not start gateway adapter {name}.");
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _stop.Cancel();
        if (_native != 0)
        {
            NativeStop(_native);
        }

        var pending = Array.Empty<Task>();
        lock (_gate)
        {
            pending = [.. _flows.Values];
        }

        try
        {
            var drain = Task.WhenAll(pending);
            drain.GetAwaiter().GetResult();
        }
        finally
        {
            var shared = Interlocked.Exchange(ref _sharedRelay, null);
            shared?.Control.Dispose();
            _relayGate.Dispose();
            if (_context.IsAllocated)
            {
                _context.Free();
            }

            _stop.Dispose();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Accept(
        nint context,
        int protocol,
        uint source,
        ushort sourcePort,
        uint destination,
        ushort destinationPort)
    {
        var handle = GCHandle.FromIntPtr(context);
        var adapter = (GatewayAdapter)handle.Target!;
        try
        {
            if (adapter._stop.IsCancellationRequested)
            {
                return 0;
            }

            var guard = adapter._guard;
            if (guard is null)
            {
                return 1;
            }

            var target = new Endpoint(destination, destinationPort);
            if (guard.DropHop(destination))
            {
                return 0;
            }

            return protocol != Udp || guard.TryAdmit(source, target) ? 1 : 0;
        }
        catch (Exception ex)
        {
            adapter._logger.LogError(ex, "Gateway admission failed");
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Open(
        nint context,
        ulong flow,
        int protocol,
        uint source,
        ushort sourcePort,
        uint destination,
        ushort destinationPort)
    {
        var handle = GCHandle.FromIntPtr(context);
        var adapter = (GatewayAdapter)handle.Target!;
        var origin = new Endpoint(source, sourcePort);
        var target = new Endpoint(destination, destinationPort);
        try
        {
            return adapter.StartFlow(flow, protocol, origin, target) ? 1 : 0;
        }
        catch (Exception ex)
        {
            adapter._logger.LogError(ex, "Gateway flow could not start");
            return 0;
        }
    }

    private bool StartFlow(ulong flow, int protocol, Endpoint source, Endpoint destination)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            var work = Task.Run(() => ForwardAsync(flow, protocol, source, destination, _stop.Token));
            _flows.Add(flow, work);
            _ = work.ContinueWith(
                _ =>
                {
                    lock (_gate)
                    {
                        _flows.Remove(flow);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Log(nint context, int level, nint line, int length)
    {
        var handle = GCHandle.FromIntPtr(context);
        var adapter = (GatewayAdapter)handle.Target!;
        try
        {
            var text = Marshal.PtrToStringUTF8(line, length);
            if (level == 0)
            {
                adapter._logger.LogDebug("Gateway stack: {Message}", text);
            }
            else
            {
                adapter._logger.LogWarning("Gateway stack: {Message}", text);
            }
        }
        catch (Exception)
        {
        }
    }

    private readonly record struct Transfer(int Length, Endpoint Peer);
    internal readonly record struct Endpoint(uint Address, ushort Port);

    private static async Task<Transfer> TransferAsync(
        ulong flow,
        Memory<byte> data,
        bool write = false,
        Endpoint peer = default)
    {
        var completion = new TaskCompletionSource<Transfer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = GCHandle.Alloc(completion);
        try
        {
            using var pin = data.Pin();
            var token = GCHandle.ToIntPtr(state);
            var pending = StartTransfer(flow, pin, data.Length, write, peer, token);
            return pending ? await completion.Task.ConfigureAwait(false) : new Transfer(-1, default);
        }
        finally
        {
            state.Free();
        }
    }

    private static unsafe bool StartTransfer(
        ulong flow,
        System.Buffers.MemoryHandle memory,
        int length,
        bool write,
        Endpoint peer,
        nint token)
    {
        var buffer = (nint)memory.Pointer;
        return write
            ? NativeWrite(flow, buffer, length, peer.Address, peer.Port, token, &Complete) != 0
            : NativeRead(flow, buffer, length, token, &Complete) != 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Complete(nint state, int count, uint address, ushort port)
    {
        var handle = GCHandle.FromIntPtr(state);
        var done = (TaskCompletionSource<Transfer>)handle.Target!;
        var transfer = new Transfer(count, new Endpoint(address, port));
        done.SetResult(transfer);
    }

    [LibraryImport(Library, EntryPoint = "GatewayStart", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static unsafe partial ulong NativeStart(
        string name,
        string address,
        string routes,
        string excluded,
        int mtu,
        nint context,
        delegate* unmanaged[Cdecl]<nint, int, uint, ushort, uint, ushort, int> accept,
        delegate* unmanaged[Cdecl]<nint, ulong, int, uint, ushort, uint, ushort, int> open,
        delegate* unmanaged[Cdecl]<nint, int, nint, int, void> log);

    [LibraryImport(Library, EntryPoint = "GatewayStop")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static partial void NativeStop(ulong id);

    [LibraryImport(Library, EntryPoint = "GatewayCloseFlow")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static partial void NativeCloseFlow(ulong flow);

    [LibraryImport(Library, EntryPoint = "GatewayRead")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static unsafe partial int NativeRead(
        ulong flow,
        nint buffer,
        int capacity,
        nint state,
        delegate* unmanaged[Cdecl]<nint, int, uint, ushort, void> complete);

    [LibraryImport(Library, EntryPoint = "GatewayWrite")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static unsafe partial int NativeWrite(
        ulong flow,
        nint buffer,
        int length,
        uint address,
        ushort port,
        nint state,
        delegate* unmanaged[Cdecl]<nint, int, uint, ushort, void> complete);
}
