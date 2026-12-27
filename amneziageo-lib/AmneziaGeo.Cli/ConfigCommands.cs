using System.Globalization;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Cli;

/// <summary>
/// Configuration catalogue: import, edit, export and the per-config transport, DNS and geo settings.
/// </summary>
internal static class ConfigCommands
{
    /// <summary>
    /// Runs one config command.
    /// </summary>
    public static async Task<int> RunAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return Reply.Usage("usage: amneziageo config <list|show|link|import|edit|rename|copy|remove|order|dns|exclusions|websocket|proxy|mtu|inbound|routing|signal|hold|geo>");
        }

        var rest = (IReadOnlyList<string>)[.. args.Skip(1)];
        return args[0] switch
        {
            "list" => List(agent),
            "show" => await ShowAsync(agent, rest).ConfigureAwait(false),
            "link" => await LinkAsync(agent, rest).ConfigureAwait(false),
            "import" => await ImportAsync(agent, rest).ConfigureAwait(false),
            "edit" => await EditAsync(agent, rest).ConfigureAwait(false),
            "rename" => rest.Count == 2
                ? Reply.Report(await agent.SendAsync(IpcContract.OpRenameConfig, rest[0], rest[1]).ConfigureAwait(false), $"renamed to {rest[1]}")
                : Reply.Usage("usage: amneziageo config rename <name> <new-name>"),
            "copy" => rest.Count == 2
                ? Reply.Report(await agent.SendAsync(IpcContract.OpCopyConfig, rest[0], rest[1]).ConfigureAwait(false), $"copied to {rest[1]}")
                : Reply.Usage("usage: amneziageo config copy <name> <new-name>"),
            "remove" => rest.Count == 1
                ? Reply.Report(await agent.SendAsync(IpcContract.OpRemoveConfig, rest[0]).ConfigureAwait(false), $"removed {rest[0]}")
                : Reply.Usage("usage: amneziageo config remove <name>"),
            "order" => rest.Count > 0
                ? Reply.Report(await agent.SendAsync(IpcContract.OpReorderConfigs, [.. rest]).ConfigureAwait(false), "order saved")
                : Reply.Usage("usage: amneziageo config order <name> [<name>...]"),
            "dns" => await DnsAsync(agent, rest).ConfigureAwait(false),
            "vpn-dns" => await VpnDnsAsync(agent, rest).ConfigureAwait(false),
            "exclusions" => await ExclusionsAsync(agent, rest).ConfigureAwait(false),
            "websocket" => await WebSocketAsync(agent, rest).ConfigureAwait(false),
            "proxy" => await TransportProxyCommands.SelectAsync(agent, rest).ConfigureAwait(false),
            "mtu" => await MtuAsync(agent, rest).ConfigureAwait(false),
            "inbound" => await InboundAsync(agent, rest).ConfigureAwait(false),
            "routing" => await RoutingAsync(agent, rest).ConfigureAwait(false),
            "signal" => await SignalAsync(agent, rest).ConfigureAwait(false),
            "hold" => await HoldAsync(agent, rest).ConfigureAwait(false),
            "geo" => await GeoAsync(agent, rest).ConfigureAwait(false),
            _ => Reply.Usage($"unknown config command '{args[0]}'"),
        };
    }

    private static int List(IAgentLink agent)
    {
        var configs = agent.Snapshot.Configs;
        if (Output.Json)
        {
            Output.AsJson(configs);
            return Exit.Ok;
        }

        var rows = configs
            .Select(config => (IReadOnlyList<string>)
            [
                config.Name,
                config.Endpoint.Length > 0 ? config.Endpoint : "-",
                config.GeoSplit ? $"on ({config.Rules.Count.ToString(CultureInfo.InvariantCulture)})" : "off",
                Proxy(config),
                config.Dns.Length > 0 ? config.Dns : "-",
                VpnDnsCell(config),
                Inbound(config),
                Routing(config),
                Signal(config),
                Hold(config),
                config.Status,
            ])
            .ToList();

        Output.Table(["NAME", "ENDPOINT", "GEO", "PROXY", "DNS", "VPN DNS", "INBOUND", "ROUTING", "SIGNAL", "HOLD", "STATE"], rows, "no configurations yet");
        return Exit.Ok;
    }

    // Names the selected proxy.
    private static string Proxy(ConfigEntry config) => config.TransportProxyChosen
        ? config.TransportProxy is { } reference ? reference.Source + "/" + reference.Id : "none"
        : config.WebSocket ? Front(config) : "-";

    // Names the websocket front the tunnel is carried to, or says that the server offers none.
    private static string Front(ConfigEntry config) =>
        config.WebSocketFront.Length > 0 ? config.WebSocketFront : "no front";

    // Names the inbound scope in the words the command takes.
    private static string Inbound(ConfigEntry config) =>
        !config.AllowInbound ? "off" : config.InboundNetwork ? "network" : "host";

    // Names the routing switch, and that the server holds it on.
    private static string Routing(ConfigEntry config) =>
        config.ServerListsOnly ? "on (server lists only)" : config.UseRouting ? "on" : "off";

    // Names whether the config takes the signal of its server to disconnect.
    private static string Signal(ConfigEntry config) => config.AllowSignal ? "on" : "off";

    // Names whether the config holds its traffic while its tunnel is repaired.
    private static string Hold(ConfigEntry config) => config.HoldTraffic ? "on" : "off";

    // Names who the names through the VPN are asked of, with the choice of the config where it makes one.
    private static string VpnDnsCell(ConfigEntry config)
    {
        var shown = config.VpnDnsNetwork ? "network" : config.VpnDnsShown.Length > 0 ? config.VpnDnsShown : "-";

        return config.VpnDnsMode is VpnDnsMode.Default or VpnDnsMode.Network ? shown : $"{shown} ({VpnDns.NameOf(config.VpnDnsMode)})";
    }

    private static async Task<int> ShowAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count != 1)
        {
            return Reply.Usage("usage: amneziageo config show <name>");
        }

        return Reply.Payload(await agent.SendAsync(IpcContract.OpGetConfig, args[0]).ConfigureAwait(false));
    }

    private static async Task<int> LinkAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count != 1)
        {
            return Reply.Usage("usage: amneziageo config link <name>");
        }

        var ack = await agent.SendAsync(IpcContract.OpGetConfig, args[0], IpcContract.ExportLink).ConfigureAwait(false);
        if (!ack.Ok)
        {
            return Reply.Report(ack);
        }

        var link = VpnLinkCodec.Encode(ack.Message, args[0]);
        Output.Line(link);
        return Exit.Ok;
    }

    private static async Task<int> ImportAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        var flags = Flags.Parse(args, "stdin");
        if (!flags.Allowed("file", "link", "text", "stdin"))
        {
            return Reply.Usage(flags.Error!);
        }

        if (!TextInput.TryRead(flags, out var text, out var error))
        {
            return Reply.Usage(error);
        }

        if (flags.Positional.Count > 1)
        {
            return Reply.Usage("usage: amneziageo config import [<name>] (--file <path> | --link <url> | --text <s> | --stdin)");
        }

        // An address is downloaded by the agent, which keeps what it serves as a subscription.
        if (SubscriptionCodec.LooksLikeAddress(text))
        {
            var address = text.Trim();
            if (SubscriptionCodec.IsPlainAddress(address))
            {
                Output.Error("the address is plain http: the keys it serves travel unencrypted");
            }

            var named = flags.Positional.Count > 0 ? flags.Positional[0] : SubscriptionCodec.AddressName(address);

            // Названное имя получает и конфигурация, если подписка принесёт одну.
            var sent = flags.Positional.Count > 0 ? new[] { address, named, named } : new[] { address, named };
            return Reply.Report(await agent.SendAsync(IpcContract.OpAddSubscription, sent).ConfigureAwait(false));
        }

        var imported = VpnLinkCodec.TryDecode(text);
        var confText = imported?.ConfText ?? text;
        if (!VpnLinkCodec.LooksLikeConf(confText) && XrayClientProfile.Read(confText) is null)
        {
            return Reply.Usage("expected an AmneziaWG configuration, Xray JSON, a VPN link or a subscription URL");
        }

        var name = flags.Positional.Count > 0
            ? flags.Positional[0]
            : Suggest(agent, imported?.Name ?? VpnLinkCodec.HostName(confText));

        if (name is null)
        {
            return Reply.Usage("the configuration name could not be derived from the input; pass it explicitly");
        }

        var ack = await agent.SendAsync(IpcContract.OpImportConfig, name, confText).ConfigureAwait(false);
        var config = ack.ImportedConfig ?? name;
        var message = $"imported {config}";
        return Reply.Report(ack, message);
    }

    private static async Task<int> EditAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        var flags = Flags.Parse(args, "stdin");
        if (!flags.Allowed("file", "text", "stdin"))
        {
            return Reply.Usage(flags.Error!);
        }

        if (flags.Positional.Count != 1)
        {
            return Reply.Usage("usage: amneziageo config edit <name> (--file <path> | --text <s> | --stdin)");
        }

        if (!TextInput.TryRead(flags, out var text, out var error))
        {
            return Reply.Usage(error);
        }

        var confText = VpnLinkCodec.TryDecode(text)?.ConfText ?? text;
        return Reply.Report(await agent.SendAsync(IpcContract.OpEditConfig, flags.Positional[0], confText).ConfigureAwait(false), $"saved {flags.Positional[0]}");
    }

    private static async Task<int> DnsAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count is < 1 or > 2)
        {
            return Reply.Usage("usage: amneziageo config dns <name> [<servers>]");
        }

        var servers = args.Count > 1 ? args[1] : string.Empty;
        return Reply.Report(await agent.SendAsync(IpcContract.OpSetConfigDns, args[0], servers).ConfigureAwait(false));
    }

    private static async Task<int> VpnDnsAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count is < 2 or > 3 || VpnDns.Read(args[1]) is not { } mode || (mode == VpnDnsMode.Own) != (args.Count == 3))
        {
            return Reply.Usage("usage: amneziageo config vpn-dns <name> default | network | server | own <servers>");
        }

        return Reply.Report(await agent.SendAsync(IpcContract.OpSetConfigVpnDns, args[0], VpnDns.NameOf(mode), args.Count == 3 ? args[2] : string.Empty).ConfigureAwait(false));
    }

    private static async Task<int> ExclusionsAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        var flags = Flags.Parse(args, "stdin", "clear");
        if (!flags.Allowed("file", "stdin", "list", "clear"))
        {
            return Reply.Usage(flags.Error!);
        }

        if (flags.Positional.Count != 1)
        {
            return Reply.Usage("usage: amneziageo config exclusions <name> (--file <path> | --stdin | --list a,b,c | --clear)");
        }

        var text = flags.Has("clear") ? string.Empty : flags.Value("list");
        if (text is null && !TextInput.TryRead(flags, out text, out var error))
        {
            return Reply.Usage(error);
        }

        return Reply.Report(await agent.SendAsync(IpcContract.OpSetConfigExclusions, flags.Positional[0], text ?? string.Empty).ConfigureAwait(false));
    }

    private static async Task<int> WebSocketAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        var flags = Flags.Parse(args);
        if (!flags.Allowed("host", "port", "mtu", "ipv6", "router"))
        {
            return Reply.Usage(flags.Error!);
        }

        if (flags.Positional.Count != 2 || !Toggle.TryParse(flags.Positional[1], out var on))
        {
            return Reply.Usage("usage: amneziageo config websocket <name> on|off [--host <h>] [--port <n>] [--mtu <n>] [--ipv6 auto|on|off] [--router on|off]");
        }

        if (flags.Value("port") is { } named && ConfigTransport.PortSent(named) < 0)
        {
            return Reply.Usage("--port takes a port from 1 to 65535");
        }

        if (flags.Value("host") is { } address && !WsEndpoint.Dials(address))
        {
            return Reply.Usage("--host takes a host, a host with its port, or a ws or wss address");
        }

        var stored = agent.Snapshot.Configs.FirstOrDefault(config => config.Name == flags.Positional[0]);
        var port = flags.Value("port") ?? (stored?.WebSocketPort ?? 0).ToString(CultureInfo.InvariantCulture);
        var host = flags.Value("host") ?? stored?.WebSocketHost ?? string.Empty;

        // An unset MTU goes over empty; the agents read that as the default.
        var storedMtu = stored?.Mtu ?? 0;
        var mtu = flags.Value("mtu") ?? (storedMtu > 0 ? storedMtu.ToString(CultureInfo.InvariantCulture) : string.Empty);

        // A size the command names stands for the custom mode.
        var sized = flags.Value("mtu") is { Length: > 0 };
        if (sized && !(MtuModes.TryParse(mtu, out var asked, out _) && asked == MtuMode.Custom))
        {
            return Reply.Usage($"--mtu takes a size from {MtuModes.MinMtu} to {MtuModes.MaxMtu}");
        }

        var mode = sized ? MtuMode.Custom : stored?.MtuMode ?? MtuMode.Auto;
        var ipv6 = flags.Value("ipv6") ?? Ipv6Modes.Text(stored?.Ipv6Mode ?? (stored is null ? Ipv6Mode.Auto : stored.UseIpv6 ? Ipv6Mode.On : Ipv6Mode.Off));
        if (Ipv6Modes.Read(ipv6) is not { } ipv6Mode)
        {
            return Reply.Usage("--ipv6 takes auto, on or off");
        }

        var router = flags.Value("router") ?? ((stored?.UseRouter ?? true) ? "on" : "off");
        if (!Toggle.TryParse(router, out var useRouter))
        {
            return Reply.Usage("--router takes on or off");
        }

        return Reply.Report(await agent.SendAsync(
            IpcContract.OpSetWebSocket,
            flags.Positional[0],
            Toggle.Text(on),
            mtu,
            Ipv6Modes.Text(ipv6Mode),
            MtuModes.Text(mode),
            Toggle.Text(useRouter),
            Toggle.Text(stored?.AllowInbound ?? false),
            Toggle.Text(stored?.InboundNetwork ?? false),
            Toggle.Text(stored?.UseRouting ?? true),
            port,
            host,
            "legacy").ConfigureAwait(false));
    }

    // The size travels with the rest of the transport, so the stored fields are resent untouched beside it.
    private static async Task<int> MtuAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count != 2 || !MtuModes.TryParse(args[1], out var mode, out var value))
        {
            return Reply.Usage($"usage: amneziageo config mtu <name> auto|config|<{MtuModes.MinMtu}-{MtuModes.MaxMtu}>");
        }

        var stored = agent.Snapshot.Configs.FirstOrDefault(config => config.Name == args[0]);
        if (stored is null)
        {
            return Reply.Usage($"unknown config: {args[0]}");
        }

        // Only the custom mode carries a size.
        var size = mode == MtuMode.Custom ? value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        return Reply.Report(await agent.SendAsync(
            IpcContract.OpSetWebSocket,
            args[0],
            stored.WebSocket ? "on" : "off",
            size,
            Ipv6Modes.Text(stored.Ipv6Mode ?? (stored.UseIpv6 ? Ipv6Mode.On : Ipv6Mode.Off)),
            MtuModes.Text(mode),
            stored.UseRouter ? "on" : "off").ConfigureAwait(false));
    }

    // Access from the tunnel travels with the rest of the transport, so the stored fields are resent untouched beside it.
    private static async Task<int> InboundAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count != 2 || Scope(args[1]) is not { } scope)
        {
            return Reply.Usage("usage: amneziageo config inbound <name> off|host|network");
        }

        var stored = agent.Snapshot.Configs.FirstOrDefault(config => config.Name == args[0]);
        if (stored is null)
        {
            return Reply.Usage($"unknown config: {args[0]}");
        }

        return Reply.Report(await agent.SendAsync(
            IpcContract.OpSetWebSocket,
            args[0],
            stored.WebSocket ? "on" : "off",
            stored.Mtu > 0 ? stored.Mtu.ToString(CultureInfo.InvariantCulture) : string.Empty,
            Ipv6Modes.Text(stored.Ipv6Mode ?? (stored.UseIpv6 ? Ipv6Mode.On : Ipv6Mode.Off)),
            MtuModes.Text(stored.MtuMode),
            stored.UseRouter ? "on" : "off",
            scope.Allow ? "on" : "off",
            scope.Network ? "on" : "off").ConfigureAwait(false));
    }

    // The routing switch travels with the rest of the transport, so the stored fields are resent untouched beside it.
    private static async Task<int> RoutingAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count != 2 || !Toggle.TryParse(args[1], out var on))
        {
            return Reply.Usage("usage: amneziageo config routing <name> on|off");
        }

        var stored = agent.Snapshot.Configs.FirstOrDefault(config => config.Name == args[0]);
        if (stored is null)
        {
            return Reply.Usage($"unknown config: {args[0]}");
        }

        return Reply.Report(await agent.SendAsync(
            IpcContract.OpSetWebSocket,
            args[0],
            stored.WebSocket ? "on" : "off",
            stored.Mtu > 0 ? stored.Mtu.ToString(CultureInfo.InvariantCulture) : string.Empty,
            Ipv6Modes.Text(stored.Ipv6Mode ?? (stored.UseIpv6 ? Ipv6Mode.On : Ipv6Mode.Off)),
            MtuModes.Text(stored.MtuMode),
            stored.UseRouter ? "on" : "off",
            stored.AllowInbound ? "on" : "off",
            stored.InboundNetwork ? "on" : "off",
            Toggle.Text(on)).ConfigureAwait(false));
    }

    private static async Task<int> SignalAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count != 2 || !Toggle.TryParse(args[1], out var on))
        {
            return Reply.Usage("usage: amneziageo config signal <name> on|off");
        }

        return Reply.Report(await agent.SendAsync(IpcContract.OpSetSignal, args[0], Toggle.Text(on)).ConfigureAwait(false));
    }

    private static async Task<int> HoldAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count != 2 || !Toggle.TryParse(args[1], out var on))
        {
            return Reply.Usage("usage: amneziageo config hold <name> on|off");
        }

        return Reply.Report(await agent.SendAsync(IpcContract.OpSetHoldTraffic, args[0], Toggle.Text(on)).ConfigureAwait(false));
    }

    // What the word stands for: no access, the server alone, or every device of the tunnel network.
    private static (bool Allow, bool Network)? Scope(string value) => value.ToLowerInvariant() switch
    {
        "off" => (false, false),
        "host" => (true, false),
        "network" => (true, true),
        _ => null,
    };

    private static async Task<int> GeoAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count < 2 || !Toggle.TryParse(args[1], out var on))
        {
            return Reply.Usage("usage: amneziageo config geo <name> on|off [rule...]");
        }

        // A per-config split has one bucket, so a role prefix carries nothing here.
        var rules = args.Skip(2).Select(Rules.Normalize).Select(Rules.StripProxyRole).ToArray();
        if (Rules.FirstInvalidBare(rules) is { } invalid)
        {
            return Reply.Usage($"'{invalid}' is not a rule; expected <geosite:x|geoip:x|domain:x|cidr:x|app:x>, roles belong to routing lists");
        }

        return Reply.Report(await agent.SendAsync(IpcContract.OpSetGeo, [args[0], Toggle.Text(on), .. rules]).ConfigureAwait(false));
    }

    // A free name derived from the imported link, so an unnamed import still lands somewhere sensible.
    private static string? Suggest(IAgentLink agent, string? candidate)
    {
        if (candidate is not { Length: > 0 })
        {
            return null;
        }

        var taken = agent.Snapshot.Configs.Select(config => config.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return UniqueName.ResolveParen(candidate, taken);
    }
}
