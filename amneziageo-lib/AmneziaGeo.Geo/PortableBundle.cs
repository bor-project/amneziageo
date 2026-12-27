using System.Text.Json;
using System.Text.Json.Serialization;

using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

/// <summary>
/// Selective snapshot of configs and routing lists. Configs carry keys in clear; only rule tokens travel.
/// </summary>
public static class PortableBundle
{
    /// <summary>
    /// Marker stored in every bundle so import can reject unrelated JSON.
    /// </summary>
    public const string FormatTag = "amneziageo-bundle";

    /// <summary>
    /// The version 3 schema for explicit transport proxy selections.
    /// </summary>
    public const int CurrentVersion = 3;

    private static readonly JsonSerializerOptions _options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Exported selection of configs and routing lists.
    /// </summary>
    public sealed record Bundle(
        string Format,
        int Version,
        IReadOnlyList<ConfigBlock> Configs,
        IReadOnlyList<RoutingBlock> RoutingLists,
        // Version 1 pairings; read on import, never written.
        IReadOnlyList<ProfileBlock>? Profiles = null,
        // What was in use when the bundle was written, so a restore comes back to the same server and list.
        string? ActiveConfig = null,
        string? ActiveRoutingList = null,
        string? ActiveRoutingListId = null);

    /// <summary>
    /// A standalone config and its network, routing and transport settings.
    /// </summary>
    public sealed record ConfigBlock(
        string Name,
        string ConfigText,
        TransportBlock? Transport,
        GeoBlock? Geo,
        string? Dns = null,
        string? Exclusions = null,
        string? VpnDnsMode = null,
        string? VpnDns = null,
        ProxySelectionBlock? TransportProxy = null)
    {
        /// <summary>
        /// Adds the configuration's explicit proxy choice.
        /// </summary>
        public async Task<ConfigBlock> WithTransportProxyAsync(IStateStore store, string name, CancellationToken ct = default) =>
            this with { TransportProxy = await TransportProxyPortability.ExportAsync(store, name, ct).ConfigureAwait(false) };

        /// <summary>
        /// Applies the configuration's explicit proxy choice.
        /// </summary>
        public Task ApplyTransportProxyAsync(IStateStore store, string name, CancellationToken ct = default) =>
            TransportProxyPortability.ApplyAsync(store, name, TransportProxy, ct);

        /// <summary>
        /// Returns the block of a config with its name servers of the names that go through the VPN, none where it
        /// holds the choice of the server.
        /// </summary>
        public ConfigBlock WithVpnDns(ConfigDns? dns) =>
            dns is null || (dns.VpnMode == Decl.VpnDnsMode.Default && dns.VpnServers.Length == 0)
                ? this
                : this with { VpnDnsMode = Decl.VpnDns.NameOf(dns.VpnMode), VpnDns = dns.VpnServers };

        /// <summary>
        /// Saves the name servers the block carries for a config: the ones of the names that go directly and the
        /// choice for the names that go through the VPN.
        /// </summary>
        public async Task ApplyDnsAsync(IStateStore store, string name, CancellationToken ct)
        {
            var mode = Decl.VpnDns.Read(VpnDnsMode);
            if (Dns is null && mode is null && VpnDns is null)
            {
                return;
            }

            await Decl.VpnDns.SaveAsync(store, name, Dns, mode, VpnDns, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// WebSocket transport, tunnel MTU, and the IPv6 opt-in. Empty Host reuses the config's Endpoint host.
    /// </summary>
    public sealed record TransportBlock(bool UseWebSocket, string Host, int Port, int Mtu, bool UseIpv6 = false, MtuMode MtuMode = MtuMode.Auto, bool UseRouter = true, bool AllowInbound = false, bool InboundNetwork = false, bool UseRouting = true, bool AllowSignal = true, bool HoldTraffic = true, int ServicesPort = 0, Ipv6Mode? Ipv6Mode = null);

    /// <summary>
    /// Geo split toggle and rule tokens.
    /// </summary>
    public sealed record GeoBlock(bool Split, IReadOnlyList<string> Rules);

    /// <summary>
    /// A shared routing list: rule tokens, optional traffic settings and the lasting id that tells it apart; a
    /// bundle of an earlier build carries no id.
    /// </summary>
    public sealed record RoutingBlock(
        string Name,
        IReadOnlyList<string> Rules,
        RoutingSettingsBlock? Settings,
        string? Id = null);

    /// <summary>
    /// A routing list's traffic policy: bypass entries, UDP handling, split or full mode.
    /// </summary>
    public sealed record RoutingSettingsBlock(string Exclusions, bool AllUdp, string Mode = "split", bool UseGlobalProxy = false);

    /// <summary>
    /// A version 1 profile reference: bound config and routing list by name; either may be null.
    /// </summary>
    public sealed record ProfileBlock(
        string Name,
        string? Config,
        string? RoutingList,
        bool UseRouting);

    /// <summary>
    /// Serializes a bundle to indented JSON.
    /// </summary>
    public static string Serialize(Bundle bundle)
    {
        var standalone = Standalone(bundle);
        return JsonSerializer.Serialize(standalone, _options);
    }

    /// <summary>
    /// Parses a bundle from JSON. Throws <see cref="JsonException"/> on malformed input.
    /// </summary>
    public static Bundle? Deserialize(string json)
    {
        var bundle = JsonSerializer.Deserialize<Bundle>(json, _options);
        if (bundle?.Format != FormatTag || bundle.Version > CurrentVersion)
        {
            return bundle;
        }

        if (bundle.Version <= 2 && bundle.RoutingLists is null)
        {
            var legacy = JsonSerializer.Deserialize<LegacyLists>(json, _options);
            if (legacy?.Lists is not null)
            {
                bundle = bundle with { RoutingLists = legacy.Lists };
            }
        }

        return Standalone(bundle);
    }

    private sealed record LegacyLists(IReadOnlyList<RoutingBlock>? Lists);

    private static Bundle Standalone(Bundle bundle)
    {
        if (bundle.Configs is null || bundle.RoutingLists is null)
        {
            throw new JsonException();
        }

        var configs = bundle.Configs.Select(Standalone).ToArray();
        return bundle with { Configs = configs };
    }

    private static ConfigBlock Standalone(ConfigBlock block)
    {
        if (block?.ConfigText is not { } text)
        {
            throw new JsonException();
        }

        var link = text.Trim();
        if (!XrayLinkCodec.IsLink(link))
        {
            return block;
        }

        if (!XrayLinkCodec.TryRead(link, out _))
        {
            throw new JsonException();
        }

        var standalone = XrayHelloVerifier.UnsignedLink(link);
        return block with { ConfigText = standalone };
    }
}
