using System.IO.Compression;
using AmneziaGeo.Dal;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Serilog.Parsing;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// What the name subsystem writes lands in the resolver log, and the agent log keeps the rest.
/// </summary>
public sealed class ResolverLogTests : IAsyncLifetime
{
    private const string ResolverTable = "dns";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ageo-resolver-log-{Guid.NewGuid():N}");
    private SqliteLogStore _store = null!;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _store = new SqliteLogStore(Path.Combine(_root, "log.db"));
        await _store.InitializeAsync();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _store.Dispose();
        _store.ClearPool();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }

        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("port-in-use")]
    [InlineData("proxy-no-response")]
    [InlineData("system-resolver")]
    public Task ConfirmedDnsFailureIsStoredAtTheDefaultLevel(string reason)
    {
        var level = new LogLevelController();
        var recent = new RecentLog();
        using var output = new Serilog.LoggerConfiguration()
            .MinimumLevel.ControlledBy(level.Floor)
            .Enrich.With(new LogSourceEnricher())
            .WriteTo.Sink(new LogDbSink(_store, recent, level))
            .CreateLogger();
        using var factory = new SerilogLoggerFactory(output);
        var logger = factory.CreateLogger<DnsHealthService>();
        var portInUse = reason == "port-in-use";
        var listener = new DnsListenerStatus(portInUse ? null : "127.0.0.1", null, portInUse, portInUse ? "dnsfilter" : null);
        var timeout = new DnsHealthResult(DnsHealthOutcome.Timeout);
        logger.LogWarning("unrelated warning");
        var local = reason == "system-resolver" ? new DnsHealthResult(DnsHealthOutcome.OwnAnswer) : timeout;
        DnsHealthService.RecordFailure(logger, "test", listener, timeout, portInUse ? null : local, null, null,
            ("Ethernet #1: [192.0.2.1]", portInUse ? "127.0.0.1:53 PID 42 (dnsfilter)" : "(none observed)"));

        return VerifyFailureAsync(reason, recent);
    }

    private async Task VerifyFailureAsync(string reason, RecentLog recent)
    {
        var row = Assert.Single(await RowsAsync(ResolverTable).ConfigureAwait(false));
        Assert.Equal("ERR", row.Level);
        Assert.Equal(nameof(DnsHealthService), row.Source);
        Assert.Contains(reason, row.Message, StringComparison.Ordinal);
        Assert.Contains("Timeout", row.Message, StringComparison.Ordinal);
        Assert.Contains("192.0.2.1", row.Message, StringComparison.Ordinal);
        Assert.Contains(reason == "port-in-use" ? "PID 42 (dnsfilter)" : "127.0.0.1", row.Message, StringComparison.Ordinal);
        Assert.Equal(row.Message, recent.Snapshot().Last().Message);
        Assert.Empty(await RowsAsync(SqliteLogStore.AgentTable).ConfigureAwait(false));

        var state = new SqliteStateStore(Path.Combine(_root, "state.db"));
        await state.InitializeAsync().ConfigureAwait(false);
        try
        {
            var bundle = new DiagnosticsBundle(state, _store);
            var path = await bundle.WriteAsync(_root, "test", LogFormat.Render, new BundleSources()).ConfigureAwait(false);
            using var archive = ZipFile.OpenRead(path);
            using var dns = new StreamReader(archive.GetEntry("dns.log")!.Open());
            Assert.Contains(reason, await dns.ReadToEndAsync().ConfigureAwait(false), StringComparison.Ordinal);
        }
        finally
        {
            state.ClearPool();
        }
    }

    [Theory]
    [InlineData("DnsProxy")]
    [InlineData("DomainTracker")]
    [InlineData("DnsHealthService")]
    [InlineData("DnsAnswerLearner")]
    [InlineData("DnsConfigurator")]
    [InlineData("AppDnsTracker")]
    [InlineData("LocalDohGuard")]
    [InlineData("FleetLentNames")]
    public async Task ARowOfTheNameSubsystem_GoesToTheResolverLog(string source)
    {
        Emit(source, LogEventLevel.Debug, "example.org A/IPv4: answered from cache");

        var row = Assert.Single(await RowsAsync(ResolverTable));
        Assert.Equal(source, row.Source);
        Assert.Equal("DBG", row.Level);
        Assert.Empty(await RowsAsync(SqliteLogStore.AgentTable));
    }

    [Theory]
    [InlineData("TunnelRunner")]
    [InlineData("ConfigRunner")]
    [InlineData("agent")]
    public async Task ARowOfAnythingElse_StaysInTheAgentLog(string source)
    {
        Emit(source, LogEventLevel.Information, "the tunnel is up");

        Assert.Equal(source, Assert.Single(await RowsAsync(SqliteLogStore.AgentTable)).Source);
        Assert.Empty(await RowsAsync(ResolverTable));
    }

    [Fact]
    public async Task TheResolverLog_IsReadFromALevelUp()
    {
        Emit("DnsProxy", LogEventLevel.Debug, "example.org A/IPv4: answered from cache");
        Emit("DnsProxy", LogEventLevel.Warning, "the resolver in the tunnel stopped answering");
        await _store.FlushAsync();

        var page = await _store.QueryAsync(ResolverTable, null, 10, 4, null);

        Assert.Equal("WRN", Assert.Single(page.Rows).Level);
    }

    [Fact]
    public async Task TheResolverLog_IsSearchedBySourceToo()
    {
        Emit("DnsProxy", LogEventLevel.Information, "DNS is now handled here");
        Emit("DomainTracker", LogEventLevel.Information, "example.org: 2 new addresses now go through the tunnel");
        await _store.FlushAsync();

        var page = await _store.QueryAsync(ResolverTable, null, 10, null, "DomainTracker");

        Assert.Equal("DomainTracker", Assert.Single(page.Rows).Source);
        Assert.Equal(1, await _store.CountAsync(ResolverTable, null, "DomainTracker"));
    }

    [Fact]
    public async Task ClearingTheResolverLog_LeavesTheAgentLog()
    {
        Emit("DnsProxy", LogEventLevel.Information, "DNS is now handled here");
        Emit("TunnelRunner", LogEventLevel.Information, "the tunnel is up");

        await _store.ClearAsync(ResolverTable);

        Assert.Empty(await RowsAsync(ResolverTable));
        Assert.Single(await RowsAsync(SqliteLogStore.AgentTable));
    }

    [Fact]
    public async Task TheResolverLog_IsCutToItsOwnNewestRows()
    {
        for (var index = 0; index < 5; index++)
        {
            Emit("DnsProxy", LogEventLevel.Debug, $"lookup {index}");
        }

        Emit("TunnelRunner", LogEventLevel.Information, "the tunnel is up");
        await _store.FlushAsync();

        var removed = await _store.PruneAsync(ResolverTable, 2);

        Assert.Equal(3, removed);
        Assert.Equal(["lookup 4", "lookup 3"], (await RowsAsync(ResolverTable)).Select(row => row.Message));
        Assert.Single(await RowsAsync(SqliteLogStore.AgentTable));
    }

    [Fact]
    public async Task TheResolverLog_IsRenderedWithItsLevelAndSource()
    {
        Emit("DnsProxy", LogEventLevel.Warning, "the resolver in the tunnel stopped answering");
        await _store.FlushAsync();

        var text = await _store.RenderAsync(ResolverTable, LogFormat.Render);

        Assert.Contains("[WRN] DnsProxy the resolver in the tunnel stopped answering", text, StringComparison.Ordinal);
    }

    // Hands the sink one event the way the host does: the rendered message, its level and the source set on it.
    private void Emit(string source, LogEventLevel level, string message)
    {
        var template = new MessageTemplateParser().Parse(message);
        var properties = new[] { new LogEventProperty("Source", new ScalarValue(source)) };
        new LogDbSink(_store).Emit(new LogEvent(DateTimeOffset.Now, level, null, template, properties));
    }

    private async Task<IReadOnlyList<LogRow>> RowsAsync(string table)
    {
        await _store.FlushAsync();
        return (await _store.QueryAsync(table, null, 100, null, null)).Rows;
    }
}
