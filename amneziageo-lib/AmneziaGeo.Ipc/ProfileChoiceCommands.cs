using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

public static class ProfileChoiceCommands
{
    /// <summary>
    /// Сохраняет параметры TUN профиля Xray.
    /// </summary>
    public static Task<IpcAck> SetXrayTunAsync(
        IStateStore store,
        IReadOnlyList<string> args,
        CancellationToken ct = default)
    {
        return SetXrayTunAsync(store, args, store.GetConfigTextAsync, ct);
    }

    public static async Task<IpcAck> SetXrayTunAsync(
        IStateStore store,
        IReadOnlyList<string> args,
        Func<string, CancellationToken, Task<string?>> readText,
        CancellationToken ct = default)
    {
        if (args.Count != 2 || !XrayTunOptions.TryRead(args[1], out var options))
        {
            var message = IpcMessage.Key("Config_XrayTunInvalid");
            return new(false, message);
        }

        var name = args[0];
        var text = await readText(name, ct).ConfigureAwait(false);
        if (!XrayClientProfile.IsConfig(text))
        {
            return new(false, "unknown-config");
        }

        var transport = await store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
        if (options.FakeDns == XrayFakeDnsMode.Server && transport?.XrayTun?.FakeDns != XrayFakeDnsMode.Server)
        {
            var offer = await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false);
            var effective = ClientProfileSettings.Resolve(name, text, transport, null, offer);
            if (effective.Locked.HasFlag(ProfileChoice.Dns) || !ServerRoutePlan.SupportsFakeDns(offer.Routes))
            {
                var message = IpcMessage.Key(OfferedRoutes.Unavailable);
                return new(false, message);
            }
        }

        if (transport is null && options == XrayTunOptions.Default)
        {
            return new(true, string.Empty);
        }

        transport ??= new ConfigTransport(name, false, 0) { Ipv6Mode = Ipv6Mode.Auto };
        var update = transport with { XrayTun = options == XrayTunOptions.Default ? null : options };
        await store.SetConfigTransportAsync(update, ct).ConfigureAwait(false);
        return new(true, string.Empty);
    }

    /// <summary>
    /// Сохраняет изменённые пользователем параметры профиля.
    /// </summary>
    public static Task<IpcAck> SetAsync(
        IStateStore store,
        IReadOnlyList<string> args,
        CancellationToken ct = default)
    {
        return SetAsync(store, args, store.GetConfigTextAsync, ct);
    }

    public static async Task<IpcAck> SetAsync(
        IStateStore store,
        IReadOnlyList<string> args,
        Func<string, CancellationToken, Task<string?>> readText,
        CancellationToken ct = default)
    {
        if (args.Count != 8)
        {
            return new(false, "invalid-profile-settings");
        }

        var name = args[0];
        var text = await readText(name, ct).ConfigureAwait(false);
        if (!XrayClientProfile.TryEndpoint(text, out _))
        {
            return new(false, "unknown-config");
        }

        var local = await store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
        var dns = await store.GetConfigDnsAsync(name, ct).ConfigureAwait(false);
        var offer = await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false);
        var current = ClientProfileSettings.Resolve(name, text, local, dns, offer);
        var update = local ?? new ConfigTransport(name, false, 0) { Ipv6Mode = Ipv6Mode.Auto };
        var changed = ProfileChoice.None;
        if (args[1].Length > 0)
        {
            if (!MtuModes.TryParse(args[1], out var mode, out var size) || mode == MtuMode.Config)
            {
                return new(false, "invalid-mtu");
            }

            changed |= ProfileChoice.Mtu;
            update = update with { MtuMode = mode, Mtu = size };
        }

        if (args[2].Length > 0)
        {
            if (Ipv6Modes.Read(args[2]) is not { } ipv6)
            {
                return new(false, "invalid-ipv6");
            }

            changed |= ProfileChoice.Ipv6;
            update = update with { Ipv6Mode = ipv6, UseIpv6 = ipv6 == Ipv6Mode.On };
        }

        for (var index = 3; index <= 5; index++)
        {
            if (args[index].Length == 0)
            {
                continue;
            }

            if (!bool.TryParse(args[index], out var value))
            {
                return new(false, "invalid-profile-setting");
            }

            switch (index)
            {
                case 3:
                    changed |= ProfileChoice.Routing;
                    update = update with { UseRouting = value };
                    break;
                case 4:
                    changed |= ProfileChoice.Hold;
                    update = update with { HoldTraffic = value };
                    break;
                case 5:
                    changed |= ProfileChoice.Signal;
                    update = update with { AllowSignal = value };
                    break;
            }
        }

        if ((changed & current.Locked) != 0 || args[6].Length > 0 && current.Locked.HasFlag(ProfileChoice.Dns))
        {
            var message = IpcMessage.Key("Transport_ManagedByServer");
            return new(false, message);
        }

        if (args[6].Length > 0)
        {
            if (VpnDns.Read(args[6]) is not { } mode)
            {
                return new(false, "invalid-dns-mode");
            }

            var servers = mode == VpnDnsMode.Own ? args[7].Trim() : null;
            if (VpnDns.Odd(servers).Count != 0 || VpnDns.LacksV4(servers))
            {
                return new(false, "invalid-dns-servers");
            }

            await VpnDns.SaveAsync(store, name, null, mode, servers, ct).ConfigureAwait(false);
        }

        if (changed != ProfileChoice.None)
        {
            update = update with { Choices = update.Choices | changed };
            await store.SetConfigTransportAsync(update, ct).ConfigureAwait(false);
        }

        return new(true, string.Empty);
    }
}
