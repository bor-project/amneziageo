using System.Globalization;
using AmneziaGeo.Localization;

namespace AmneziaGeo.Cli;

/// <summary>
/// The console itself: parses the command line, reaches the agent and runs one command.
/// </summary>
public static class CliRunner
{
    /// <summary>
    /// Seconds a command waits for its reply when --timeout is absent.
    /// </summary>
    public const int DefaultTimeoutSeconds = 60;

    /// <summary>
    /// Runs one command line and returns the process exit code.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, ICliHost host, CancellationToken ct)
    {
        var globals = GlobalOptions.Split(args);
        if (globals.Error is { } parseError)
        {
            Output.Error(parseError);
            return Exit.Usage;
        }

        var language = globals.Value("lang") ?? Environment.GetEnvironmentVariable("AMNEZIAGEO_LANG");
        if (host.WindowLanguage is { } window)
        {
            // The window keeps its language: only this command answers in the one asked for.
            CultureInfo.CurrentUICulture = Loc.CultureOf(language ?? window);
        }
        else
        {
            Loc.Instance.ApplyStartupCulture(language);
        }

        Output.Json = globals.Has("json");
        Output.Quiet = globals.Has("quiet");
        TextInput.StandardInput = host.StandardInput;

        var rest = globals.Rest;
        if (globals.Has("version") || (rest.Count > 0 && rest[0] == "version"))
        {
            return await VersionAsync(host, ct).ConfigureAwait(false);
        }

        if (rest.Count > 0 && rest[0] == "about")
        {
            return await AboutAsync(host, ct).ConfigureAwait(false);
        }

        if (globals.Has("help") || globals.Has("h") || rest.Count == 0 || rest[0] == "help")
        {
            Output.Line(Usage(host));
            return rest.Count == 0 && !globals.Has("help") && !globals.Has("h") ? Exit.Usage : Exit.Ok;
        }

        if (host.TryRunLocalAsync(rest, ct) is { } local)
        {
            return await local.ConfigureAwait(false);
        }

        var timeout = TimeSpan.FromSeconds(Seconds(globals.Value("timeout"), DefaultTimeoutSeconds));
        var wait = TimeSpan.FromSeconds(Seconds(Environment.GetEnvironmentVariable("AMNEZIAGEO_CONNECT_WAIT"), 5));
        var agent = await host.ConnectAsync(timeout, wait, ct).ConfigureAwait(false);
        try
        {
            if (agent is null)
            {
                Output.Error(host.UnreachableHint());
                return Exit.Unreachable;
            }

            if (host.TryRunWithAgentAsync(agent, rest, ct) is { } platform)
            {
                return await platform.ConfigureAwait(false);
            }

            return await DispatchAsync(agent, host, rest, ct).ConfigureAwait(false);
        }
        finally
        {
            (agent as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// The help text, with the platform's own commands folded in.
    /// </summary>
    public static string Usage(ICliHost host)
    {
        var extra = host.ExtraUsage.Length > 0 ? host.ExtraUsage.TrimEnd() + "\n\n" : string.Empty;
        return $"""
            {host.ExeName} - console client of the AmneziaGeo agent.

            usage: {host.ExeName} [global options] <group> <command> [arguments]

            global options
              --json              print machine-readable JSON instead of tables
              --lang en|ru        output language (default: $AMNEZIAGEO_LANG, else the system language)
              --timeout <sec>     how long to wait for a reply (default: {DefaultTimeoutSeconds.ToString(CultureInfo.InvariantCulture)}, geo downloads need more)
              --quiet             print only what was asked for
              --help, -h          this help
              --version           client and agent version

            about
              about                             version, license, terms of use and privacy

            connection
              status                            what the agent runs and what it would run
              watch                             follow status changes until interrupted
              select <config>                   choose what the next connect binds to
              up [<config>]                     connect (optionally selecting first)
              down                              disconnect

            configurations
              config list
              config show <name>                print the current wg-quick or Xray configuration
              config link <name>                export a VPN link or Xray JSON, including the original signed link when available
              config import [<name>] (--file <path> | --link <url> | --text <s> | --stdin)
                                                an http(s) address is downloaded as a subscription
              config edit <name> (--file <path> | --text <s> | --stdin)
              config rename <name> <new-name>
              config copy <name> <new-name>
              config remove <name>
              config order <name> [<name>...]   the order they are listed in
              config dns <name> [<servers>]     DNS for the names that go directly; omit to clear
              config vpn-dns <name> default|network|server|own [<servers>]
                                                DNS for the names that go through the VPN: what the server
                                                picked, the network, the resolver of the server, or these
              config exclusions <name> (--file <path> | --stdin | --list a,b,c | --clear)
              config websocket <name> on|off [--host <h>] [--port <n>] [--mtu <n>]
                                             [--ipv6 on|off] [--router on|off]
              config proxy <name> none|<source/id>    transport proxy from the common catalog
              config mtu <name> auto|config|<number>   packet size: picked, from the text, or set here
              config inbound <name> off|host|network    nobody, the server, or the whole tunnel network
              config routing <name> on|off              take the routing list or keep off it
              config signal <name> on|off               let the server take the tunnel down or not
              config hold <name> on|off                 hold what the tunnel carries while it reconnects
              config geo <name> on|off [rule...]

            routing lists
              routing list
              routing use <id|name|none>
              routing show <id|name>
              routing create <name> [rule...]
              routing set <id|name> [rule...]       replace every rule
              routing add <id|name> <rule...>       append rules; a listed token takes the new role
              routing delete-rule <id|name> <rule...>
              routing remove <id|name>
              routing update <id|name>              take the newer version its server handed out
              routing order <id|name> [<id|name>...] the order they are listed in
              routing settings <id|name>
              routing configure <id|name> [--exclusions <a,b>] [--exclusions-file <p>]
                                          [--all-udp on|off] [--global-proxy on|off]

            A rule is "<role>|<token>" where role is proxy, direct or block, and token is
            geosite:<category>, geoip:<country>, domain:<name>, app:<id>, or an address/CIDR.
            A bare token without a role is treated as proxy.

            geo databases
              geo list [--filter <text>]        categories the loaded bases expose
              geo show <rule> [--limit <n>]     what a category expands to
              geo update [<source>]             re-download the sources and rebuild the lists
              geo check [<source>]              ask whether a newer file exists, without downloading
              geo download                      seed the default sources and download them
              source list
              source add geosite|geoip <url>
              source edit <name> geosite|geoip <url>
              source remove <name>

            subscriptions
              sub list                          what is subscribed to, and what the panel reports
              sub add <url> [<name>]            read a subscription and bring its configurations in
              sub refresh [<name>]              read it again: new appear, changed are rewritten
              sub remove <name> [--configs]     drop it, and with --configs what it brought in

            agent settings
              settings show
              settings set <key> <value>
              Known keys: log-level (error|warning|info|debug|trace), route-log (on|off),
              survive-reboot (on|off, come back connected after a reboot), periodic-reconnect-enabled (on|off),
              periodic-reconnect-interval-seconds (5..3600), route-ttl-seconds,
              dns-transport (auto|plain|doh, how the resolver behind the tunnel is asked),
              local-doh (auto|off|on, how the system is made to reach the name proxy),
              split-route-limit (1000..100000, Android: entries a list holds in the route table before the relay
              decides, 11000 by default).

            transport proxies
              transport-proxy list
              transport-proxy showlocal <source/id>   local definition with its credential
              transport-proxy save --config <name> (--file <path> | --stdin)
              transport-proxy save <local-id> [--config <name>] (--file <path> | --stdin)
              transport-proxy remove <source/id>
              transport-proxy probe <source/id>

            local proxy
              proxy show                        where it listens and what it asks for
              proxy on [--socks <port>] [--http <port>] [--anon on|off] [--auth <user:password>|off]
              proxy off

            access point
              hotspot show                      what the access point carries and who is on it
              hotspot on [--ssid <name>] [--password <password>] [--band auto|2.4|5]
              hotspot off
              The access point stands on its own switch, apart from the proxy.

            logs and diagnostics
              log tail [--table ageo|dns|routes|checks] [--limit <n>] [--level <token>] [--search <text>]
              log follow [--table ...] [--level ...] [--search ...] [--interval <sec>]
                --interval sets the polling delay when log events are unavailable
              log clear [--table ageo|dns|routes|checks]
              log export [--table ageo|dns|routes|checks] [--out <path>]
              log say <text>                    mark the agent log from a test script
              runtime                           the configuration the next connect would use
              sessions [--filter <text>]        every address the tunnel decides for, and why
              subnets                           local subnets, ready to paste into exclusions
              tunnel-subnets                    private networks and hosts the configurations reach
              apps [--filter <text>]            what per-app rules can address here
              doctor                            check the things a headless install gets wrong
              check                             measure the channel leg by leg and name the culprit
              check channel [host]              the same, timed against a destination you name
              check <target>                    why a domain, address, app: or geo rule goes where it goes
              diag collect                      write a redacted support bundle and print its path
              update check                      ask whether a newer application exists

            portable bundles
              bundle export [--all] [--config <n>]... [--list <n>]... [--out <path>]
              bundle import (--file <path> | --stdin) [--policy new|replace|skip|merge]

            the contract itself
              ops [--probe]                     operations of the protocol; --probe asks this agent
                                                which of them it implements
              ipc <op> [arg...]                 send any operation verbatim and print its reply

            {extra}environment
              AMNEZIAGEO_LANG             output language when --lang is absent
              AMNEZIAGEO_CONNECT_WAIT     seconds to wait for the agent to answer (default: 5)

            Exit codes: 0 done, 1 the agent refused, 2 wrong usage, 3 agent unreachable,
            5 not implemented by this agent.
            """;
    }

    private static async Task<int> DispatchAsync(IAgentLink agent, ICliHost host, IReadOnlyList<string> rest, CancellationToken ct)
    {
        var arguments = (IReadOnlyList<string>)[.. rest.Skip(1)];
        return rest[0] switch
        {
            "status" or "watch" or "select" or "up" or "down" => await StatusCommands.RunAsync(agent, rest[0], arguments, ct).ConfigureAwait(false),
            "config" => await ConfigCommands.RunAsync(agent, arguments).ConfigureAwait(false),
            "routing" => await RoutingCommands.RunAsync(agent, arguments).ConfigureAwait(false),
            "geo" or "source" => await GeoCommands.RunAsync(agent, rest[0], arguments).ConfigureAwait(false),
            "sub" => await SubscriptionCommands.RunAsync(agent, arguments).ConfigureAwait(false),
            "settings" => await SettingsCommands.RunAsync(agent, arguments).ConfigureAwait(false),
            "transport-proxy" => await TransportProxyCommands.RunAsync(agent, arguments).ConfigureAwait(false),
            "proxy" => await ProxyCommands.RunAsync(agent, arguments).ConfigureAwait(false),
            "hotspot" => await HotspotCommands.RunAsync(agent, arguments).ConfigureAwait(false),
            "log" or "runtime" or "sessions" or "subnets" or "tunnel-subnets" or "doctor" or "diag" or "check" => await DiagCommands.RunAsync(agent, host, rest[0], arguments, ct).ConfigureAwait(false),
            "bundle" => await BundleCommands.RunAsync(agent, arguments).ConfigureAwait(false),
            "ipc" or "ops" or "apps" or "update" => await OpsCommands.RunAsync(agent, rest[0], arguments).ConfigureAwait(false),
            _ => Reply.Usage($"unknown command '{rest[0]}'; run '{host.ExeName} help'"),
        };
    }

    // The client version is known without the agent; the agent's own is worth a short dial.
    private static async Task<int> VersionAsync(ICliHost host, CancellationToken ct)
    {
        var client = typeof(CliRunner).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var link = await host.ConnectAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        try
        {
            var agent = link?.Snapshot.AgentVersion ?? "(agent unreachable)";
            if (Output.Json)
            {
                Output.AsJson(new { client, agent });
                return Exit.Ok;
            }

            Output.Pairs([("client", client), ("agent", agent)]);
            return Exit.Ok;
        }
        finally
        {
            (link as IDisposable)?.Dispose();
        }
    }

    // Версия приложения от агента, без агента версия консоли; лицензия и ссылки на тексты.
    private static async Task<int> AboutAsync(ICliHost host, CancellationToken ct)
    {
        const string site = "https://bor-project.github.io/amneziageo/";
        const string license = "GPL-3.0-or-later";
        const string source = "https://github.com/bor-project/amneziageo";
        var link = await host.ConnectAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        try
        {
            var version = link?.Snapshot.AgentVersion is { Length: > 0 } agent
                ? agent
                : typeof(CliRunner).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
            var page = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? ".ru.html" : ".html";
            var terms = site + "TERMS" + page;
            var privacy = site + "PRIVACY" + page;
            var thirdParty = site + "THIRD-PARTY" + page;
            if (Output.Json)
            {
                Output.AsJson(new { version, license, terms, privacy, thirdParty, source });
                return Exit.Ok;
            }

            Output.Pairs([("version", version), ("license", license), ("terms", terms), ("privacy", privacy), ("third-party", thirdParty), ("source", source)]);
            return Exit.Ok;
        }
        finally
        {
            (link as IDisposable)?.Dispose();
        }
    }

    private static int Seconds(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : fallback;
}
