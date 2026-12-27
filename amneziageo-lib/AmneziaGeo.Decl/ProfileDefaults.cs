namespace AmneziaGeo.Decl;

public interface IProfileDefaults
{
    XrayTunSettings Tunnel { get; }
    XrayTunOptions Options { get; }
    ConfigTransport Transport(string name);
}

public sealed class ProfileDefaults : IProfileDefaults
{
    public static IProfileDefaults BuiltIn { get; } = new ProfileDefaults();

    public XrayTunSettings Tunnel { get; } = new(MtuModes.MaxMtu, true);
    public XrayTunOptions Options { get; } = new();

    public ConfigTransport Transport(string name) =>
        new(name, false, 0) { Ipv6Mode = Ipv6Mode.Auto };
}
