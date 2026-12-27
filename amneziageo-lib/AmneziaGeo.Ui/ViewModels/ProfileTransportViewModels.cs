using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed class AmneziaWgTransportViewModel : ConfigTransportViewModel
{
    /// <summary>
    /// ctor
    /// </summary>
    public AmneziaWgTransportViewModel(
        IAgentConnection connection,
        string name,
        ConfigItemViewModel? item) : base(
        connection, name, item?.UseWebSocket ?? false, item?.Mtu ?? 0, item?.UseIpv6 ?? false,
        item?.MtuMode ?? Decl.MtuMode.Auto, item?.ResolvedMtu ?? 0, item?.UseRouter ?? true, item?.AllowInbound ?? false,
        item?.InboundNetwork ?? false, item?.Address ?? string.Empty, item?.WebSocketOffered ?? false,
        item?.UseRouting ?? true, item?.WebSocketManual ?? false, item?.Endpoint ?? string.Empty,
        item?.WebSocketHost ?? string.Empty, item?.WebSocketPort ?? 0, item?.AllowSignal ?? true,
        item?.SignalOffered ?? false, item?.HoldTraffic ?? true, item?.VpnDnsMode ?? Decl.VpnDnsMode.Default,
        item?.VpnDns ?? string.Empty, item?.VpnDnsShown ?? string.Empty, item?.VpnDnsNetwork ?? false,
        item?.ServerDns ?? string.Empty, item?.DefaultDns ?? string.Empty, item?.DefaultDnsNetwork ?? false,
        item?.Ipv6Mode, item?.Ipv6Available)
    {
    }
}

internal sealed class XrayTransportViewModel : ConfigTransportViewModel
{
    /// <summary>
    /// ctor
    /// </summary>
    public XrayTransportViewModel(
        IAgentConnection connection,
        string name,
        ConfigItemViewModel item) : base(
        connection, name, false, item.Mtu, item.UseIpv6, item.MtuMode, item.ResolvedMtu,
        useRouting: item.UseRouting, endpoint: item.Endpoint, allowSignal: false, holdTraffic: item.HoldTraffic,
        vpnDnsMode: item.VpnDnsMode, vpnDns: item.VpnDns, vpnDnsShown: item.VpnDnsShown, vpnDnsNetwork: item.VpnDnsNetwork,
        serverDns: item.ServerDns, defaultDns: item.DefaultDns, defaultDnsNetwork: item.DefaultDnsNetwork,
        ipv6Mode: item.Ipv6Mode, ipv6Available: item.Ipv6Available)
    {
        SetXray(true);
        CanEditSource = item.Subscription.Length == 0;
        TunEditor = new XrayTunEditorViewModel(connection, name);
        TunEditor.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(XrayTunEditorViewModel.UseProfileDns))
            {
                OnPropertyChanged(nameof(DnsSelection));
                OnPropertyChanged(nameof(ShowXrayDnsAddresses));
            }
        };
    }

    public override bool CanEditSource { get; }
    public override XrayTunEditorViewModel TunEditor { get; }
}
