using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Linux.App;

internal sealed class VpnHandoff : IDisposable
{
    private readonly HashSet<IPEndPoint> _destinations = [];
    private readonly HashSet<IPEndPoint> _httpsOnly = [];
    private readonly AgentLog _log;
    private readonly string _device;
    private readonly Lazy<HandoffGroup?> _group;
    private IPAddress[] _resolvers = [];
    private bool _preparing;

    /// <summary>
    /// ctor
    /// </summary>
    public VpnHandoff(AgentLog log, string device)
    {
        _log = log;
        _device = device;
        _group = new Lazy<HandoffGroup?>(() => HandoffGroup.Open(log));
    }

    public bool Active { get; private set; }

    public async Task<bool> BeginPreparationAsync()
    {
        if (!Active)
        {
            _preparing = await BeginAsync().ConfigureAwait(false);
        }

        return Active;
    }

    public Task EndPreparationAsync() => _preparing ? EndAsync() : Task.CompletedTask;

    public async Task<bool> BeginAsync()
    {
        if (Active)
        {
            return true;
        }

        if (!VpnHandoffRules.ValidDevice(_device))
        {
            return false;
        }

        _destinations.Clear();
        _httpsOnly.Clear();
        _resolvers = [];
        Active = await ApplyAsync().ConfigureAwait(false);
        return Active;
    }

    public async Task AllowAsync(
        string host,
        int port,
        CancellationToken ct,
        bool httpsOnly = false)
    {
        if (!Active || string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
        {
            return;
        }

        try
        {
            var addresses = await ResolveAsync(host, ct).ConfigureAwait(false);
            var changed = false;
            foreach (var ip in addresses.Take(16))
            {
                if (!IPAddress.IsLoopback(ip) && !ip.IsIPv6LinkLocal)
                {
                    var endpoint = new IPEndPoint(ip, port);
                    if (_destinations.Add(endpoint))
                    {
                        changed = true;
                        if (httpsOnly)
                        {
                            _httpsOnly.Add(endpoint);
                        }
                    }
                    else if (!httpsOnly)
                    {
                        changed |= _httpsOnly.Remove(endpoint);
                    }
                }
            }

            if (changed)
            {
                await ApplyAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            _log.Error("tunnel", "resolving a VPN server for the handoff failed", ex);
        }
    }

    private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            return [address];
        }

        var text = ResolvConf.ReadText();
        var upstream = VpnHandoffRules.Resolvers(text);
        if (!_resolvers.SequenceEqual(upstream))
        {
            _resolvers = upstream;
            await ApplyAsync().ConfigureAwait(false);
        }

        return await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
    }

    private async Task<bool> ApplyAsync()
    {
        var needsDns = _resolvers.Length > 0 || _destinations.Any(point => point.Port == 53);
        var owner = needsDns ? _group.Value?.Path : null;
        if (owner is not null && await InstallAsync(owner).ConfigureAwait(false))
        {
            return true;
        }

        return await InstallAsync(null).ConfigureAwait(false);
    }

    private async Task<bool> InstallAsync(string? owner)
    {
        var input = VpnHandoffRules.Build(_device, _destinations, _httpsOnly, owner, _resolvers);
        var result = await Shell.RunAsync("nft", CancellationToken.None, input).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            _log.Warn("tunnel", $"could not protect the VPN handoff: {result.Output}");
            return false;
        }

        return true;
    }

    public async Task EndAsync(bool startup = false)
    {
        if (!Active && !startup)
        {
            return;
        }

        var result = await Shell.RunAsync("nft", CancellationToken.None, "delete", "table", "inet", VpnHandoffRules.Table).ConfigureAwait(false);
        if (result.ExitCode != 0 && !startup)
        {
            _log.Warn("tunnel", $"could not release VPN handoff protection: {result.Output}");
            return;
        }

        _destinations.Clear();
        _httpsOnly.Clear();
        _resolvers = [];
        Active = false;
        _preparing = false;
    }

    public void Dispose()
    {
        try
        {
            EndAsync().GetAwaiter().GetResult();
        }
        finally
        {
            if (_group.IsValueCreated)
            {
                _group.Value?.Dispose();
            }
        }
    }
}
