using System.Text.Json;

namespace AmneziaGeo.Decl;

[Flags]
public enum ProfileChoice
{
    None = 0,
    Mtu = 1,
    Ipv6 = 2,
    Routing = 4,
    Hold = 8,
    Signal = 16,
    Dns = 32,
    Inbound = 64,
}

/// <summary>
/// Применяет настройки hello к локальному выбору профиля.
/// </summary>
public sealed partial record ClientProfileSettings(ConfigTransport? Transport, ConfigDns? Dns, ProfileChoice Locked)
{
    public static ClientProfileSettings Resolve(
        string name,
        string? text,
        ConfigTransport? local,
        ConfigDns? dns,
        ServerOffer? offer,
        IProfileDefaults? defaults = null)
    {
        if (offer?.Policy is { } policy)
        {
            return Apply(name, text, local, dns, offer, policy, defaults);
        }

        if (!XrayClientProfile.IsConfig(text) || offer is not { Ours: true })
        {
            return new(local, dns, ProfileChoice.None);
        }

        var transport = local ?? (defaults ?? ProfileDefaults.BuiltIn).Transport(name);
        var locked = ProfileChoice.None;
        var settings = offer.Features.ContainsKey("xrayProfile") ? null : offer.Arguments("clientSettings");
        if (settings is { ValueKind: JsonValueKind.Object } fields)
        {
            foreach (var field in fields.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.Object
                    || !field.Value.TryGetProperty("value", out var value)
                    || !field.Value.TryGetProperty("policy", out var mode)
                    || mode.ValueKind != JsonValueKind.String
                    || mode.GetString() is not ("required" or "default"))
                {
                    continue;
                }

                var required = mode.ValueEquals("required");
                var choice = ReadChoice(field.Name);
                if (choice == ProfileChoice.None || !required && (transport.Choices & choice) != 0)
                {
                    continue;
                }

                switch (choice)
                {
                    case ProfileChoice.Mtu when value.ValueKind == JsonValueKind.Number
                        && value.TryGetInt32(out var mtu) && mtu is >= MtuModes.MinMtu and <= MtuModes.MaxMtu:
                        transport = transport with { MtuMode = MtuMode.Custom, Mtu = mtu };
                        break;
                    case ProfileChoice.Ipv6 when value.ValueKind == JsonValueKind.String:
                        var ipv6 = value.GetString();
                        if (Ipv6Modes.Read(ipv6) is not { } ipv6Mode)
                        {
                            continue;
                        }

                        transport = transport with { Ipv6Mode = ipv6Mode, UseIpv6 = ipv6Mode == Ipv6Mode.On };
                        break;
                    case ProfileChoice.Dns when value.ValueKind == JsonValueKind.String:
                        var requested = value.GetString();
                        var resolver = offer.Dns()?.Resolver;
                        if (VpnDns.Read(requested) is not { } dnsMode || dnsMode == VpnDnsMode.Own
                            || dnsMode == VpnDnsMode.Server && (resolver is null || !VpnDns.HasV4(resolver))
                            || !required && dns is { VpnMode: not VpnDnsMode.Default })
                        {
                            continue;
                        }

                        dns = (dns ?? new ConfigDns(name, string.Empty)) with { VpnMode = dnsMode };
                        break;
                    case ProfileChoice.Hold or ProfileChoice.Signal or ProfileChoice.Routing
                        when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        var enabled = value.GetBoolean();
                        transport = choice switch
                        {
                            ProfileChoice.Hold => transport with { HoldTraffic = enabled },
                            ProfileChoice.Signal => transport with { AllowSignal = enabled && offer.SignalAllowed },
                            _ => transport with { UseRouting = enabled },
                        };
                        break;
                    default:
                        continue;
                }

                if (required)
                {
                    locked |= choice;
                }
            }
        }

        if (offer.PresetsOnly)
        {
            transport = transport with { UseRouting = true };
            locked |= ProfileChoice.Routing;
        }

        return new(transport, dns, locked);
    }

    private static ProfileChoice ReadChoice(string key) => key switch
    {
        "mtu" => ProfileChoice.Mtu,
        "ipv6" => ProfileChoice.Ipv6,
        "dns" => ProfileChoice.Dns,
        "routing" => ProfileChoice.Routing,
        "holdTraffic" => ProfileChoice.Hold,
        "allowSignal" => ProfileChoice.Signal,
        _ => ProfileChoice.None,
    };
}
