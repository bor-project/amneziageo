using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using AmneziaGeo.Android.Engine;

namespace AmneziaGeo.Android.Ui.Services;

/// <summary>
/// Удерживает трафик до установки маршрутов профиля.
/// </summary>
[Service(Permission = "android.permission.BIND_VPN_SERVICE", Exported = false)]
public sealed class RoutePreparationService : VpnService
{
    private const string PrepareAction = "org.amneziageo.android.PREPARE_ROUTES";

    public override IBinder? OnBind(Intent? intent)
    {
        if (intent?.Action != PrepareAction)
        {
            return base.OnBind(intent);
        }

        return new LocalBinder { Service = this };
    }

    public override void OnRevoke()
    {
        VpnBridge.RequestStop(this);
        base.OnRevoke();
    }

    private sealed class LocalBinder : Binder
    {
        internal required RoutePreparationService Service { get; init; }
    }

    private PreparedTunnel? Open(PreparationProfile profile)
    {
        using var builder = new Builder(this);
        builder.SetSession(profile.Name);
        builder.SetBlocking(true);
        builder.SetMtu(profile.Mtu);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
        {
            builder.SetMetered(false);
        }

        foreach (var address in profile.Addresses)
        {
            var (ip, prefix) = GeoVpnService.SplitCidr(address);
            builder.AddAddress(ip, prefix);
        }

        builder.AddRoute("0.0.0.0", 0);
        if (profile.Addresses.Any(address => address.Contains(':')))
        {
            builder.AddRoute("::", 0);
        }

        foreach (var dns in profile.Servers)
        {
            builder.AddDnsServer(dns);
        }

        var descriptor = builder.Establish();
        return descriptor is null ? null : new PreparedTunnel(descriptor, profile);
    }

    private sealed class RouteWatch : ConnectivityManager.NetworkCallback
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Net.IPAddress _address;

        /// <summary>
        /// ctor
        /// </summary>
        internal RouteWatch(string address)
        {
            _address = System.Net.IPAddress.Parse(address);
        }

        internal Task Ready => _ready.Task;

        public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties)
        {
            if (linkProperties.LinkAddresses.Any(address =>
                    System.Net.IPAddress.TryParse(address.Address?.HostAddress, out var value) && _address.Equals(value))
                && linkProperties.Routes.Any(route => route.IsDefaultRoute))
            {
                _ready.TrySetResult();
            }
        }
    }

    private static async Task WaitForRoutesAsync(
        Context context,
        PreparationProfile profile,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var connectivity = context.GetSystemService(ConnectivityService) as ConnectivityManager;
        if (connectivity is null)
        {
            throw new InvalidOperationException("Connectivity manager unavailable");
        }

        using var requestBuilder = new NetworkRequest.Builder();
        requestBuilder.RemoveCapability(NetCapability.NotVpn);
        requestBuilder.AddTransportType(TransportType.Vpn);
        using var request = requestBuilder.Build();
        var first = profile.Addresses[0];
        var (ip, _) = GeoVpnService.SplitCidr(first);
        using var watch = new RouteWatch(ip);
        connectivity.RegisterNetworkCallback(request!, watch);
        try
        {
            await watch.Ready.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        finally
        {
            connectivity.UnregisterNetworkCallback(watch);
        }
    }

    private sealed class Connection : Java.Lang.Object, IServiceConnection
    {
        private readonly TaskCompletionSource<RoutePreparationService?> _ready =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<RoutePreparationService?> Ready => _ready.Task;

        public void OnServiceConnected(ComponentName? name, IBinder? service)
        {
            var owner = (service as LocalBinder)?.Service;
            _ready.TrySetResult(owner);
        }

        public void OnServiceDisconnected(ComponentName? name)
        {
            _ready.TrySetResult(null);
        }
    }

    internal static async Task<PreparedTunnel?> OpenAsync(
        PreparationProfile profile,
        CancellationToken ct)
    {
        var context = Application.Context;
        using var intent = new Intent(context, typeof(RoutePreparationService));
        intent.SetAction(PrepareAction);
        using var connection = new Connection();
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!context.BindService(intent, connection, Bind.AutoCreate))
            {
                return null;
            }

            try
            {
                var timeout = TimeSpan.FromSeconds(5);
                var service = await connection.Ready.WaitAsync(timeout, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var tun = service?.Open(profile);
                if (tun is null)
                {
                    return null;
                }

                var ready = false;
                try
                {
                    await WaitForRoutesAsync(context, profile, timeout, ct).ConfigureAwait(false);
                    ready = true;
                    return tun;
                }
                finally
                {
                    if (!ready)
                    {
                        using (tun)
                        {
                            tun.Close();
                        }
                    }
                }
            }
            finally
            {
                context.UnbindService(connection);
            }
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or TimeoutException or InvalidOperationException)
        {
            var error = Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Error("AmneziaGeo", "waiting for platform routes failed", error);
            return null;
        }
    }
}
