using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AmneziaGeo.Linux.App;

internal sealed class VpnHandoff
{
    private const string Table = "amneziageo_handoff";
    private readonly HashSet<IPEndPoint> _destinations = [];
    private readonly HashSet<IPEndPoint> _httpsOnly = [];
    private readonly AgentLog _log;
    private readonly string _device;
    private bool _preparing;

    /// <summary>
    /// ctor
    /// </summary>
    public VpnHandoff(AgentLog log, string device)
    {
        _log = log;
        _device = device;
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

        if (_device.Length is < 1 or > 15 || _device.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.')))
        {
            return false;
        }

        _destinations.Clear();
        _httpsOnly.Clear();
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
            var addresses = IPAddress.TryParse(host, out var address)
                ? [address]
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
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

    private async Task<bool> ApplyAsync()
    {
        var rules = new StringBuilder();
        foreach (var point in _destinations)
        {
            var family = point.AddressFamily == AddressFamily.InterNetworkV6 ? "ip6" : "ip";
            var bytes = point.Address.GetAddressBytes();
            var ip = new IPAddress(bytes);
            var transport = _httpsOnly.Contains(point) ? "tcp" : "{ tcp, udp }";
            rules.AppendLine(CultureInfo.InvariantCulture,
                $"meta skuid 0 {family} daddr {ip} meta l4proto {transport} th dport {point.Port} accept");
        }

        var script = $$"""
            add table inet {{Table}}
            flush table inet {{Table}}
            table inet {{Table}} {
                chain guard {
                    type filter hook output priority -5; policy drop;
                    oifname { "lo", "{{_device}}" } accept
                    ct direction reply accept
                    meta skuid 0 meta l4proto { tcp, udp } th dport 53 accept
                    udp sport 68 udp dport 67 accept
                    udp sport 546 udp dport 547 accept
                    meta l4proto ipv6-icmp icmpv6 type { nd-neighbor-solicit, nd-neighbor-advert, nd-router-solicit } accept
                    {{rules}}
                }
                chain passing {
                    type filter hook forward priority -5; policy drop;
                    oifname "{{_device}}" accept
                    ct direction reply accept
                }
            }
            """;
        var input = script.ReplaceLineEndings("\n");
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

        var result = await Shell.RunAsync("nft", CancellationToken.None, "delete", "table", "inet", Table).ConfigureAwait(false);
        if (result.ExitCode != 0 && !startup)
        {
            _log.Warn("tunnel", $"could not release VPN handoff protection: {result.Output}");
            return;
        }

        _destinations.Clear();
        _httpsOnly.Clear();
        Active = false;
        _preparing = false;
    }
}
