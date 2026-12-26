namespace AmneziaGeo.Decl;

public sealed record XrayTunSettings(int Mtu, bool Ipv6)
{
    private static readonly XrayTunSettings BuiltIn = new(MtuModes.MaxMtu, true);

    public static XrayTunSettings Resolve(ConfigTransport? local)
    {
        var ipv6 = local?.Ipv6Mode switch
        {
            Ipv6Mode.On => true,
            Ipv6Mode.Off => false,
            null when local is not null && local.Choices.HasFlag(ProfileChoice.Ipv6) => local.UseIpv6,
            _ => BuiltIn.Ipv6,
        };
        var mtu = BuiltIn.Mtu;
        if (local is { MtuMode: MtuMode.Custom, Mtu: > 0 })
        {
            mtu = Math.Clamp(local.Mtu, MtuModes.LinkMinimum(ipv6), MtuModes.MaxMtu);
        }

        return new XrayTunSettings(mtu, ipv6);
    }
}
