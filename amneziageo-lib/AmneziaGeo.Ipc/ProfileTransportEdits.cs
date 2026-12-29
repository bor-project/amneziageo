using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

/// <summary>
/// Отделяет локальные изменения от значений, полученных при чтении профиля.
/// </summary>
public static class ProfileTransportEdits
{
    public static IpcAck Refused()
    {
        var message = IpcMessage.Key("Transport_ManagedByServer");
        return new IpcAck(false, message);
    }

    public static async Task<ConfigTransport?> MergeAsync(
        IStateStore store,
        ConfigTransport? stored,
        ConfigTransport requested,
        int argumentCount,
        string? text,
        CancellationToken ct)
    {
        var name = requested.Name;
        var offer = await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false);
        var local = stored ?? ProfileDefaults.BuiltIn.Transport(name);
        var current = ClientProfileSettings.Resolve(name, text, local, null, offer);
        var shown = current.Transport ?? local;
        var changed = ProfileChoice.None;
        if (argumentCount > 2 && (shown.MtuMode != requested.MtuMode
            || requested.MtuMode == MtuMode.Custom && shown.Mtu != requested.Mtu))
        {
            changed |= ProfileChoice.Mtu;
        }
        else if (offer.Policy is not null)
        {
            requested = requested with { MtuMode = local.MtuMode, Mtu = local.Mtu };
        }

        if (argumentCount > 3 && Ipv6Modes.Of(shown) != Ipv6Modes.Of(requested))
        {
            changed |= ProfileChoice.Ipv6;
        }
        else if (offer.Policy is not null)
        {
            requested = requested with { Ipv6Mode = local.Ipv6Mode, UseIpv6 = local.UseIpv6 };
        }

        if (argumentCount > 6 && (shown.AllowInbound != requested.AllowInbound
            || requested.AllowInbound && shown.InboundNetwork != requested.InboundNetwork))
        {
            changed |= ProfileChoice.Inbound;
        }
        else if (offer.Policy is not null)
        {
            requested = requested with { AllowInbound = local.AllowInbound, InboundNetwork = local.InboundNetwork };
        }

        if (argumentCount > 8 && shown.UseRouting != requested.UseRouting)
        {
            changed |= ProfileChoice.Routing;
        }
        else if (offer.Policy is not null)
        {
            requested = requested with { UseRouting = local.UseRouting };
        }

        return (changed & current.Locked) != 0 ? null
            : requested with { Choices = local.Choices | changed };
    }

    public static async Task<ConfigTransport?> HoldAsync(
        IStateStore store,
        ConfigTransport local,
        bool hold,
        string? text,
        CancellationToken ct)
    {
        var offer = await ServerOfferStore.ReadAsync(store, local.Name, text, ct).ConfigureAwait(false);
        var current = ClientProfileSettings.Resolve(local.Name, text, local, null, offer);
        return current.Locked.HasFlag(ProfileChoice.Hold) ? null
            : local with { HoldTraffic = hold, Choices = local.Choices | ProfileChoice.Hold };
    }
}
