using System.Runtime.InteropServices;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Signals changes to the IP state of a tunnel adapter.
/// </summary>
internal sealed partial class TunnelNetworkChanges : IDisposable
{
    private const ushort AfUnspec = 0;
    private const uint NoError = 0;
    private const int InterfaceLuidOffset = 8;
    private const int AddressLuidOffset = 32;
    private static readonly TimeSpan _retry = TimeSpan.FromMilliseconds(125);
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly ChangeCallback _onInterface;
    private readonly ChangeCallback _onAddress;
    private readonly ChangeCallback _onRoute;
    private readonly IntPtr _interfaces;
    private readonly IntPtr _addresses;
    private readonly IntPtr _routes;
    private ulong _luid;

    /// <summary>
    /// ctor
    /// </summary>
    public TunnelNetworkChanges(bool watchAddresses = true, bool watchRoutes = false)
    {
        _onInterface = OnInterface;
        _onAddress = OnAddress;
        _onRoute = OnRoute;

        if (NotifyIpInterfaceChange(AfUnspec, _onInterface, IntPtr.Zero, 0, out var interfaces) == NoError)
        {
            _interfaces = interfaces;
        }

        if (watchAddresses &&
            NotifyUnicastIpAddressChange(AfUnspec, _onAddress, IntPtr.Zero, 0, out var addresses) == NoError)
        {
            _addresses = addresses;
        }

        if (watchRoutes && NotifyRouteChange2(AfUnspec, _onRoute, IntPtr.Zero, 0, out var routes) == NoError)
        {
            _routes = routes;
        }
    }

    public ulong? FindAdapter(string alias)
    {
        if (ConvertInterfaceAliasToLuid(alias, out var luid) != NoError)
        {
            Volatile.Write(ref _luid, 0);
            return null;
        }

        Volatile.Write(ref _luid, luid);
        return luid;
    }

    public Task WaitAsync(TimeSpan remaining, CancellationToken ct, TimeSpan? retry = null)
    {
        var interval = retry ?? _retry;
        var delay = remaining < interval ? remaining : interval;
        return delay > TimeSpan.Zero ? _changed.WaitAsync(delay, ct) : Task.CompletedTask;
    }

    public void Dispose()
    {
        Unsubscribe(_routes);
        Unsubscribe(_addresses);
        Unsubscribe(_interfaces);
        GC.KeepAlive(_onRoute);
        GC.KeepAlive(_onAddress);
        GC.KeepAlive(_onInterface);
        _changed.Dispose();
    }

    private void OnInterface(IntPtr context, IntPtr row, int notification) => Signal(row, InterfaceLuidOffset);

    private void OnAddress(IntPtr context, IntPtr row, int notification) => Signal(row, AddressLuidOffset);

    private void OnRoute(IntPtr context, IntPtr row, int notification) => Signal(row, 0);

    private void Signal(IntPtr row, int luidOffset)
    {
        if (row == IntPtr.Zero)
        {
            return;
        }

        var luid = Volatile.Read(ref _luid);
        if (luid != 0 && (ulong)Marshal.ReadInt64(row, luidOffset) != luid)
        {
            return;
        }

        lock (_changed)
        {
            if (_changed.CurrentCount == 0)
            {
                _changed.Release();
            }
        }
    }

    private static void Unsubscribe(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            CancelMibChangeNotify2(handle);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ChangeCallback(IntPtr context, IntPtr row, int notification);

    [LibraryImport("iphlpapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ConvertInterfaceAliasToLuid(string alias, out ulong luid);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint NotifyIpInterfaceChange(
        ushort family,
        ChangeCallback callback,
        IntPtr context,
        byte initialNotification,
        out IntPtr handle);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint NotifyUnicastIpAddressChange(
        ushort family,
        ChangeCallback callback,
        IntPtr context,
        byte initialNotification,
        out IntPtr handle);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint NotifyRouteChange2(
        ushort family,
        ChangeCallback callback,
        IntPtr context,
        byte initialNotification,
        out IntPtr handle);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint CancelMibChangeNotify2(IntPtr handle);
}
