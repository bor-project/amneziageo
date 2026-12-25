using System.Globalization;
using System.Text.Json;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Cli;

/// <summary>
/// Logs, runtime state and the checks a headless install needs.
/// </summary>
internal static class DiagCommands
{
    private static readonly string[] _tables = ["ageo", "dns", "routes", "checks"];

    /// <summary>
    /// Runs one diagnostics command.
    /// </summary>
    public static async Task<int> RunAsync(IAgentLink agent, ICliHost host, string group, IReadOnlyList<string> args, CancellationToken ct)
    {
        return group switch
        {
            "log" => await LogAsync(agent, host, args, ct).ConfigureAwait(false),
            "runtime" => Reply.Payload(await agent.SendAsync(IpcContract.OpGetRuntimeConfig).ConfigureAwait(false)),
            "sessions" => await SessionsAsync(agent, args).ConfigureAwait(false),
            "subnets" => Reply.Payload(await agent.SendAsync(IpcContract.OpListLocalSubnets).ConfigureAwait(false)),
            "tunnel-subnets" => Reply.Payload(await agent.SendAsync(IpcContract.OpListTunnelSubnets).ConfigureAwait(false)),
            "doctor" => Doctor(agent, host),
            "check" => await CheckAsync(agent, args).ConfigureAwait(false),
            "diag" => await DiagAsync(agent, args).ConfigureAwait(false),
            _ => Reply.Usage($"unknown command '{group}'"),
        };
    }

    private static async Task<int> LogAsync(IAgentLink agent, ICliHost host, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0)
        {
            return Reply.Usage($"usage: {host.ExeName} log <tail|follow|clear|export|say>");
        }

        if (args[0] == "say")
        {
            return args.Count == 2
                ? Reply.Report(await agent.SendAsync(IpcContract.OpLogClient, args[1]).ConfigureAwait(false), "written to the agent log")
                : Reply.Usage($"usage: {host.ExeName} log say <text>");
        }

        var flags = Flags.Parse([.. args.Skip(1)]);
        if (!flags.Allowed("table", "limit", "level", "search", "out", "interval"))
        {
            return Reply.Usage(flags.Error!);
        }

        var table = flags.Value("table") ?? "ageo";
        if (!_tables.Contains(table))
        {
            return Reply.Usage("--table takes ageo, dns, routes or checks");
        }

        return args[0] switch
        {
            "tail" => await TailAsync(agent, host, table, flags).ConfigureAwait(false),
            "follow" => await FollowAsync(agent, table, flags, ct).ConfigureAwait(false),
            "clear" => Reply.Report(await agent.SendAsync(IpcContract.OpClearLog, table).ConfigureAwait(false), $"cleared {table}"),
            "export" => await ExportAsync(agent, table, flags).ConfigureAwait(false),
            _ => Reply.Usage($"unknown log command '{args[0]}'"),
        };
    }

    // The channel ladder, the sweep of every server, or one target; each answers with rows and a verdict.
    private static async Task<int> CheckAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        var target = args.Count > 0 ? args[0] : string.Empty;
        if (string.Equals(target, "servers", StringComparison.Ordinal))
        {
            return await ServersAsync(agent).ConfigureAwait(false);
        }

        // "channel" takes the destination to time the tunnel against; bare "check" leaves the agent to find it.
        if (string.Equals(target, "channel", StringComparison.Ordinal))
        {
            return await ChannelAsync(agent, args.Count > 1 ? args[1] : string.Empty).ConfigureAwait(false);
        }

        if (target.Length == 0)
        {
            return await ChannelAsync(agent, string.Empty).ConfigureAwait(false);
        }

        var ack = await agent.SendAsync(IpcContract.OpCheckTarget, target).ConfigureAwait(false);
        if (!ack.Ok)
        {
            return Reply.Report(ack);
        }

        if (Output.Json)
        {
            Output.Line(ack.Message);
            return Exit.Ok;
        }

        return Target(ack.Message);
    }

    // The ladder, timed against the destination named or the one the agent finds.
    private static async Task<int> ChannelAsync(IAgentLink agent, string source)
    {
        var ack = source.Length == 0
            ? await agent.SendAsync(IpcContract.OpCheckChannel).ConfigureAwait(false)
            : await agent.SendAsync(IpcContract.OpCheckChannel, source).ConfigureAwait(false);

        if (!ack.Ok)
        {
            return Reply.Report(ack);
        }

        if (Output.Json)
        {
            Output.Line(ack.Message);
            return Exit.Ok;
        }

        return Channel(ack.Message);
    }

    private static int Channel(string payload)
    {
        var report = CheckReport.Parse(payload);
        var rows = report.Legs.Select(leg => (IReadOnlyList<string>)[leg.Name, leg.State, leg.Describe()]).ToList();
        Output.Table(["LEG", "STATE", "MEASURED"], rows, "nothing was measured");
        if (report.Advice is { } advice)
        {
            Output.Line(advice.Describe());
        }

        Output.Line(CheckPhrase.English(report.VerdictKey, report.VerdictArgs));
        return Exit.Ok;
    }

    // Every saved server, best first in the verdict.
    private static async Task<int> ServersAsync(IAgentLink agent)
    {
        var ack = await agent.SendAsync(IpcContract.OpCheckServers).ConfigureAwait(false);
        if (!ack.Ok)
        {
            return Reply.Report(ack);
        }

        if (Output.Json)
        {
            Output.Line(ack.Message);
            return Exit.Ok;
        }

        var report = SweepReport.Parse(ack.Message);
        var rows = report.Servers
            .Select(row => (IReadOnlyList<string>)[Mark(row), row.Config, row.State, row.Describe()])
            .ToList();

        Output.Table(["", "SERVER", "STATE", "MEASURED"], rows, "nothing was measured");
        if (report.Gateway is { } gateway)
        {
            Output.Line($"{gateway.Name}: {gateway.Describe()}");
        }

        Output.Line(CheckPhrase.English(report.VerdictKey, report.VerdictArgs));
        return Exit.Ok;
    }

    // The best of the sweep, and the one the tunnel is on.
    private static string Mark(SweepRow row)
    {
        if (row.Best)
        {
            return row.Live ? "*>" : "*";
        }

        return row.Live ? ">" : string.Empty;
    }

    private static int Target(string payload)
    {
        var report = TargetReport.Parse(payload);
        var rows = report.Facts.Select(fact => (IReadOnlyList<string>)[fact.Kind, fact.Name, fact.State, fact.Detail]).ToList();
        Output.Table(["KIND", "NAME", "STATE", "DETAIL"], rows, "nothing was found");
        Output.Line(TargetPhrase.English(report.VerdictKey, report.VerdictArgs));
        return Exit.Ok;
    }

    private static async Task<int> DiagAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        if (args.Count == 0 || args[0] != "collect")
        {
            return Reply.Usage("usage: diag collect");
        }

        var ack = await agent.SendAsync(IpcContract.OpCollectDiagnostics).ConfigureAwait(false);
        return ack.Ok ? Reply.Payload(ack) : Reply.Report(ack);
    }

    private static async Task<int> TailAsync(IAgentLink agent, ICliHost host, string table, Flags flags)
    {
        var page = await ReadAsync(agent, table, flags).ConfigureAwait(false);
        if (!page.Ack.Ok)
        {
            return Reply.Report(page.Ack);
        }

        if (Output.Json)
        {
            Output.Line(page.Ack.Message);
            return Exit.Ok;
        }

        foreach (var line in page.Log.Lines.Reverse())
        {
            Output.Line(line);
        }

        if (page.Log.Lines.Count == 0)
        {
            Output.Info($"the {table} log is empty; raise the level with '{host.ExeName} settings set log-level info'");
        }

        return Exit.Ok;
    }

    private static async Task<int> FollowAsync(
        IAgentLink agent,
        string table,
        Flags flags,
        CancellationToken ct)
    {
        var interval = int.TryParse(flags.Value("interval"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 1, 60)
            : 2;
        var delay = TimeSpan.FromSeconds(interval);
        var eventPipe = agent as PipeAgentLink;
        var configuredLimit = flags.Value("limit") ?? "200";
        var pageSize = int.TryParse(configuredLimit, out var limit) ? Math.Clamp(limit, 1, 2000) : 400;
        var newest = default(string);
        var newestId = default(long?);

        try
        {
            if (eventPipe is { PreferLogEvents: true })
            {
                if (eventPipe.Snapshot.SupportsLogFollow)
                {
                    var journalExit = await FollowJournalAsync(eventPipe).ConfigureAwait(false);
                    if (journalExit is { } finished)
                    {
                        return finished;
                    }
                }

                var result = await FollowEventsAsync(eventPipe, table, () => ReadAndWriteAsync(followEvents: true), ct).ConfigureAwait(false);
                if (result is { } exit)
                {
                    return exit;
                }
            }

            while (!ct.IsCancellationRequested)
            {
                var ack = await ReadAndWriteAsync(followEvents: false).ConfigureAwait(false);
                if (!ack.Ok)
                {
                    return Reply.Report(ack);
                }

                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }

        return Exit.Ok;

        async Task<int?> FollowJournalAsync(PipeAgentLink pipe)
        {
            var level = flags.Value("level") ?? string.Empty;
            var search = flags.Value("search") ?? string.Empty;
            var cursor = 0L;
            var retryDelay = TimeSpan.FromSeconds(1);
            while (pipe.Snapshot.SupportsLogFollow)
            {
                try
                {
                    using var journal = await LogFollowClient.ConnectAsync(ct).ConfigureAwait(false);
                    while (true)
                    {
                        var query = new LogFollowQuery(table, pageSize, level, search, cursor, cursor);
                        var log = await journal.WaitAsync(query, ct).ConfigureAwait(false);
                        var connection = pipe.ConnectionId;
                        var ack = await WriteAsync(log, followEvents: true).ConfigureAwait(false);
                        if (!ack.Ok)
                        {
                            if (PipeDropped(pipe, connection, ack))
                            {
                                break;
                            }

                            return Reply.Report(ack);
                        }

                        cursor = log.Lines.Count == 0 && !log.IsDelta ? 0 : newestId.GetValueOrDefault();
                    }
                }
                catch (Exception ex) when (ex is IOException or TimeoutException)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }

                if (pipe.Snapshot.SupportsLogFollow)
                {
                    await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                }
            }

            return null;
        }

        async Task<IpcAck> ReadAndWriteAsync(bool followEvents)
        {
            var anchor = followEvents ? newestId : null;
            var (ack, log) = await ReadAsync(agent, table, flags, anchor: anchor).ConfigureAwait(false);
            if (!ack.Ok)
            {
                ct.ThrowIfCancellationRequested();
                return ack;
            }

            return await WriteAsync(log, followEvents).ConfigureAwait(false);
        }

        async Task<IpcAck> WriteAsync(LogWindow log, bool followEvents)
        {
            var latestLines = log.Lines;
            if (latestLines.Count == 0)
            {
                return new IpcAck(true, string.Empty);
            }

            if (followEvents && log.Ids is { } ids)
            {
                var upper = ids.Count > 0 ? ids[0] : newestId.GetValueOrDefault();
                var lower = newestId.GetValueOrDefault();
                var reset = upper < lower;
                if (reset)
                {
                    lower = 0;
                }

                var lines = new List<string>();
                while (log.Ids is { Count: > 0 } pageIds)
                {
                    for (var index = 0; index < pageIds.Count && pageIds[index] > lower; index++)
                    {
                        lines.Add(log.Lines[index]);
                    }

                    var oldest = pageIds[^1];
                    if (newestId is null || reset || !log.HasOlder || oldest - lower <= 1
                        || (log.IsDelta && pageIds.Count < pageSize))
                    {
                        break;
                    }

                    var (ack, previous) = await ReadAsync(agent, table, flags, oldest).ConfigureAwait(false);
                    if (!ack.Ok)
                    {
                        ct.ThrowIfCancellationRequested();
                        return ack;
                    }

                    log = previous;
                }

                lines.Reverse();
                foreach (var line in lines)
                {
                    Output.Line(line);
                }

                newestId = upper;
            }
            else
            {
                var fresh = newest is null ? log.Lines : Above(log.Lines, newest);
                foreach (var line in fresh.Reverse())
                {
                    Output.Line(line);
                }
            }

            newest = latestLines[0];
            return new IpcAck(true, string.Empty);
        }
    }

    private static async Task<int?> FollowEventsAsync(
        PipeAgentLink pipe,
        string table,
        Func<Task<IpcAck>> read,
        CancellationToken ct)
    {
        var changes = System.Threading.Channels.Channel.CreateBounded<byte>(1);
        void Wake() => changes.Writer.TryWrite(0);

        pipe.LogActivity += Wake;
        Wake();
        var watched = 0;
        try
        {
            while (await changes.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                changes.Reader.TryRead(out _);
                var connection = pipe.ConnectionId;
                if (connection == 0)
                {
                    continue;
                }

                if (watched != connection)
                {
                    var watch = await pipe.SendAsync(IpcContract.OpWatchLog, table).ConfigureAwait(false);
                    if (PipeDropped(pipe, connection, watch))
                    {
                        continue;
                    }

                    if (!watch.Ok)
                    {
                        return null;
                    }

                    watched = connection;
                }

                var ack = await read().ConfigureAwait(false);
                if (!ack.Ok && !PipeDropped(pipe, connection, ack))
                {
                    return Reply.Report(ack);
                }
            }

            return Exit.Ok;
        }
        finally
        {
            pipe.LogActivity -= Wake;
        }
    }

    private static bool PipeDropped(PipeAgentLink pipe, int connection, IpcAck ack) =>
        pipe.ConnectionId != connection || (!ack.Ok && (ack.Message is "disconnected" or "not connected to agent"
            || ack.Message.StartsWith("send failed: ", StringComparison.Ordinal)));

    private static async Task<int> ExportAsync(IAgentLink agent, string table, Flags flags)
    {
        var ack = await agent.SendAsync(IpcContract.OpExportLog, table).ConfigureAwait(false);
        if (!ack.Ok)
        {
            return Reply.Report(ack);
        }

        if (flags.Value("out") is not { Length: > 0 } path)
        {
            Output.Line(ack.Message);
            return Exit.Ok;
        }

        await File.WriteAllTextAsync(path, ack.Message).ConfigureAwait(false);
        Output.Info($"wrote {path}");
        return Exit.Ok;
    }

    // What the tunnel decides for right now: the address, the name it came with, where it goes and why.
    private static async Task<int> SessionsAsync(IAgentLink agent, IReadOnlyList<string> args)
    {
        var flags = Flags.Parse(args);
        if (!flags.Allowed("filter"))
        {
            return Reply.Usage(flags.Error!);
        }

        var ack = await agent.SendAsync(IpcContract.OpGetSessions).ConfigureAwait(false);
        if (!ack.Ok)
        {
            return Reply.Report(ack);
        }

        if (Output.Json)
        {
            Output.Line(ack.Message);
            return Exit.Ok;
        }

        var report = SessionReport.Parse(ack.Message);
        var held = (IEnumerable<LiveSession>)report.Sessions;
        if (flags.Value("filter") is { Length: > 0 } filter)
        {
            held = held.Where(row =>
                row.Host.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                row.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        var rows = held
            .Select(row => (IReadOnlyList<string>)
                [row.Host, Column(row.Name), Column(row.Route), Column(row.Reason), Left(row), row.Describe()])
            .ToList();
        Output.Table(["ADDRESS", "NAME", "WAY", "WHY", "LEFT", "HOLDS"], rows, "the tunnel decides for nothing right now");
        if (report.Mode.Length > 0)
        {
            Output.Line($"mode {report.Mode}{(report.List.Length > 0 ? $", list {report.List}" : string.Empty)}");
        }

        if (report.Held > 0)
        {
            Output.Line($"{report.Held} held, {report.Tunnel} tunnelled, {report.Direct} direct, {report.Block} blocked, "
                + $"{report.Undecided} in no rule, {report.Stalled} stalled, {CheckFormat.Bytes(report.TotalBytes)} carried");
        }

        return Exit.Ok;
    }

    // How long the row has before it is forgotten; a standing range has no clock.
    private static string Left(LiveSession row)
    {
        return row.LeftSeconds < 0 ? "-" : $"{row.LeftSeconds} s";
    }

    // A column an empty value still fills.
    private static string Column(string value)
    {
        return value.Length == 0 ? "-" : value;
    }

    private static int Doctor(IAgentLink agent, ICliHost host)
    {
        var snapshot = agent.Snapshot;
        var categories = snapshot.Sources?.Sum(source => source.CategoryCount) ?? 0;
        var checks = new List<DoctorCheck>
        {
            new("agent", true, snapshot.AgentVersion),
        };

        checks.AddRange(host.DoctorChecks(snapshot));
        checks.AddRange(
        [
            new("config selected", snapshot.SelectedTarget is { Length: > 0 }, snapshot.SelectedTarget ?? "nothing selected"),
            new("survive reboot", snapshot.SurviveReboot, snapshot.SurviveReboot ? "on" : "off: the agent will not connect after a reboot"),
            Reconnect(snapshot),
            new("geo sources", (snapshot.Sources?.Count ?? 0) > 0, $"{(snapshot.Sources?.Count ?? 0).ToString(CultureInfo.InvariantCulture)} configured"),
            new("geo categories", categories > 0, categories > 0
                ? categories.ToString(CultureInfo.InvariantCulture)
                : $"none loaded: run '{host.ExeName} geo download'"),
        ]);

        if (Output.Json)
        {
            Output.AsJson(checks.Select(check => new { name = check.Name, ok = check.Ok, detail = check.Detail }));
            return checks.All(check => check.Ok) ? Exit.Ok : Exit.Failed;
        }

        var rows = checks.Select(check => (IReadOnlyList<string>)[check.Ok ? "ok" : "!!", check.Name, check.Detail]).ToList();
        Output.Table(["", "CHECK", "DETAIL"], rows);
        return checks.All(check => check.Ok) ? Exit.Ok : Exit.Failed;
    }

    // A dropped tunnel comes back where the agent always dials again or the setting asks it to.
    private static DoctorCheck Reconnect(StatusSnapshot snapshot)
    {
        if (snapshot.ReconnectAlways)
        {
            return new("auto reconnect", true, StatusCommands.Reconnect(snapshot));
        }

        return snapshot.PeriodicReconnect
            ? new("auto reconnect", true, $"every {snapshot.PeriodicReconnectIntervalSeconds.ToString(CultureInfo.InvariantCulture)}s")
            : new("auto reconnect", false, "off: a dropped tunnel stays down");
    }

    private static async Task<(IpcAck Ack, LogWindow Log)> ReadAsync(
        IAgentLink agent,
        string table,
        Flags flags,
        long beforeId = 0,
        long? anchor = null)
    {
        var limit = flags.Value("limit") ?? "200";
        var cursor = beforeId.ToString(CultureInfo.InvariantCulture);
        var level = flags.Value("level") ?? string.Empty;
        var search = flags.Value("search") ?? string.Empty;
        var args = new[] { table, limit, cursor, level, search };
        if (anchor is > 0)
        {
            var id = anchor.Value.ToString(CultureInfo.InvariantCulture);
            args = [.. args, id, id];
        }

        var ack = await agent.SendAsync(IpcContract.OpReadLog, args).ConfigureAwait(false);
        var page = ack.Ok ? JsonSerializer.Deserialize<LogWindow>(ack.Message, IpcJson.Options) : null;
        return (ack, page ?? new LogWindow());
    }

    // Lines arrive newest first; everything before the previous newest is new.
    private static IReadOnlyList<string> Above(IReadOnlyList<string> lines, string newest)
    {
        var index = lines.ToList().IndexOf(newest);
        return index < 0 ? lines : [.. lines.Take(index)];
    }

}
