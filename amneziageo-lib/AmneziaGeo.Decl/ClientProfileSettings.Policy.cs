namespace AmneziaGeo.Decl;

public sealed partial record ClientProfileSettings
{
    private static ClientProfileSettings Apply(
        string name,
        string? text,
        ConfigTransport? local,
        ConfigDns? dns,
        ServerOffer offer,
        ProfilePolicy policy,
        IProfileDefaults? defaults)
    {
        var xray = XrayClientProfile.IsConfig(text);
        if (xray != (policy.Protocol == "xray"))
        {
            return new(local, dns, ProfileChoice.None);
        }

        var transport = local ?? (defaults ?? ProfileDefaults.BuiltIn).Transport(name);
        var chosen = Preferences(transport);
        var locked = ProfileChoice.None;
        foreach (var section in policy.Sections)
        {
            if (section.Required)
            {
                locked |= section.Choice;
            }
            else if ((chosen & section.Choice) != 0)
            {
                continue;
            }

            transport = section.Apply(transport);
        }

        if (offer.PresetsOnly)
        {
            transport = transport with { UseRouting = true };
            locked |= ProfileChoice.Routing;
        }

        return new(transport, dns, locked);
    }

    private static ProfileChoice Preferences(ConfigTransport local)
    {
        var chosen = local.Choices;
        if (local.MtuMode != MtuMode.Auto)
        {
            chosen |= ProfileChoice.Mtu;
        }

        if (local.Ipv6Mode is Ipv6Mode.On or Ipv6Mode.Off || local is { Ipv6Mode: null, UseIpv6: true })
        {
            chosen |= ProfileChoice.Ipv6;
        }

        if (!local.UseRouting)
        {
            chosen |= ProfileChoice.Routing;
        }

        if (!local.HoldTraffic)
        {
            chosen |= ProfileChoice.Hold;
        }

        if (local.AllowInbound)
        {
            chosen |= ProfileChoice.Inbound;
        }

        return chosen;
    }

    public static async Task<ConfigTransport?> TransportAsync(
        IStateStore store,
        string name,
        CancellationToken ct)
    {
        var local = await store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
        var text = await store.GetConfigTextAsync(name, ct).ConfigureAwait(false);
        var offer = await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false);
        return Resolve(name, text, local, null, offer).Transport;
    }
}
