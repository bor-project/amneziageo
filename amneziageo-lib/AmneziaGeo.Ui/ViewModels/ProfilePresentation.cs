using System.Web;
using AmneziaGeo.Decl;
using AmneziaGeo.Localization;
using Avalonia.Media;

namespace AmneziaGeo.Ui.ViewModels;

internal abstract class ProfilePresentation
{
    private static readonly ProfilePresentation WireGuard = new WireGuardProfile();
    private static readonly ProfilePresentation Xray = new XrayProfile(false);
    private static readonly ProfilePresentation XrayAvailable = new XrayProfile(true);

    public static IBrush XrayConnectedBrush => Xray.ConnectedBrush;

    public abstract IBrush ConnectedBrush { get; }
    public abstract IBrush ConnectedStatusBrush { get; }
    public abstract bool SupportsTransportProxy { get; }
    public abstract bool CanConnect { get; }
    public string? ConnectRestriction => CanConnect ? null : Loc.Instance.Get("Config_XrayUnavailable");
    public abstract bool CanExportConf { get; }
    public abstract string ExportLink(string text, string name);

    public static ProfilePresentation Select(bool isXray, bool supportsXray = false)
    {
        if (!isXray)
        {
            return WireGuard;
        }

        return supportsXray ? XrayAvailable : Xray;
    }

    private sealed class WireGuardProfile : ProfilePresentation
    {
        public override IBrush ConnectedBrush { get; } = new SolidColorBrush(Color.FromRgb(0x2A, 0x6F, 0xDB));
        public override IBrush ConnectedStatusBrush { get; } = new SolidColorBrush(Color.FromRgb(0x1A, 0x50, 0xB0));
        public override bool SupportsTransportProxy => true;
        public override bool CanConnect => true;
        public override bool CanExportConf => true;
        public override string ExportLink(string text, string name) => VpnLinkCodec.Encode(text, name);
    }

    private sealed class XrayProfile : ProfilePresentation
    {
        private static readonly IBrush XrayConnected = new SolidColorBrush(Color.FromRgb(0x08, 0x7E, 0x63));
        private static readonly IBrush XrayStatus = new SolidColorBrush(Color.FromRgb(0x15, 0x96, 0x5D));

        public override IBrush ConnectedBrush => XrayConnected;
        public override IBrush ConnectedStatusBrush => XrayStatus;
        public override bool SupportsTransportProxy => false;
        /// <summary>
        /// ctor
        /// </summary>
        public XrayProfile(bool canConnect)
        {
            CanConnect = canConnect;
        }

        public override bool CanConnect { get; }
        public override bool CanExportConf => false;
        public override string ExportLink(string text, string name) => text.Trim();
    }
}

internal sealed record XrayDetails(
    string Protocol,
    string Host,
    int Port,
    string Transport,
    string Security,
    string Flow,
    string Sni,
    string Fingerprint)
{
    public static XrayDetails? Read(string? text)
    {
        var trimmed = text?.Trim();
        if (XrayJsonConfig.Read(trimmed) is { } config)
        {
            var server = config.Servers[0];
            var (protocol, network, encryption) = config.PrimaryOutbound;
            return new XrayDetails(
                protocol.ToUpperInvariant(), server.Host, server.Port, network.ToUpperInvariant(),
                encryption.ToUpperInvariant(), string.Empty, string.Empty, string.Empty);
        }

        if (!XrayLinkCodec.TryRead(trimmed, out var endpoint))
        {
            return null;
        }

        var options = HttpUtility.ParseQueryString(endpoint.Query);
        var transport = Value("type").ToUpperInvariant();
        var security = Value("security").ToUpperInvariant();
        var flow = Value("flow");
        var protectedStream = security is "TLS" or "REALITY";
        var sni = protectedStream ? Value("sni") : string.Empty;
        var fingerprint = protectedStream ? Value("fp") : string.Empty;
        var scheme = endpoint.Scheme.ToUpperInvariant();
        return new XrayDetails(scheme, endpoint.Host, endpoint.Port, transport, security, flow, sni, fingerprint);

        string Value(string key)
        {
            var value = options[key]?.Trim();
            if (string.IsNullOrEmpty(value) || value.Any(char.IsControl))
            {
                return string.Empty;
            }

            return value;
        }
    }
}
