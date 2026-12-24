using System.IO.Pipes;
using System.Text.Json;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// The Windows agent answers the question about the link with a row for every tunnel that is measured, the one
/// it runs alone or each of the set, and the question itself keeps their echoes at the watched pace.
/// </summary>
public sealed class LinkLookTests
{
    private long _now;

    [Fact]
    public void WithNothingRunning_TheAnswerIsEmpty()
    {
        var ack = Checks(new AgentControl(), new FleetLive()).LookAtLink();

        Assert.True(ack.Ok);
        Assert.Equal(string.Empty, ack.Message);
    }

    [Fact]
    public void TheTunnelTheAgentRunsAlone_IsAnsweredAndWatched()
    {
        var control = new AgentControl();
        var probe = Measured();
        control.SetTarget("home");
        control.SetRunning(true);
        control.SetProbe(probe);

        var ack = Checks(control, new FleetLive()).LookAtLink();

        Assert.Equal(("home", probe.Now), LinkNow.TryParse(ack.Message));
        Assert.True(probe.Watched);
    }

    [Fact]
    public void EveryTunnelOfTheSet_IsAnsweredAndWatched()
    {
        var live = new FleetLive();
        var home = Measured();
        var office = Measured();
        live.Publish("home", Member(home));
        live.Publish("office", Member(office));

        var ack = Checks(new AgentControl(), live).LookAtLink();

        var rows = ack.Message.Split('\n').Select(LinkNow.TryParse).ToList();
        Assert.Equal(["home", "office"], rows.Select(row => row!.Value.Config).Order().ToList());
        Assert.True(home.Watched);
        Assert.True(office.Watched);
    }

    [Fact]
    public void ATunnelOfTheSetNothingMeasuresYet_HasNoRow()
    {
        var live = new FleetLive();
        live.Publish("home", new AgentControl());

        var ack = Checks(new AgentControl(), live).LookAtLink();

        Assert.Equal(string.Empty, ack.Message);
    }

    [Fact]
    public void OnceTheSessionIsOver_NothingOfItIsShown()
    {
        var control = Member(Measured());

        control.SetProbe(null);

        Assert.Null(control.Watch());
        Assert.Equal(LinkNow.Unknown, control.Now);
    }

    [Fact]
    public void LinkObserversExpireAndOneLeavingKeepsTheOther()
    {
        var probe = Measured();
        var firstRows = new List<LinkNow>();
        var secondRows = new List<LinkNow>();
        var first = probe.Observe(firstRows.Add);
        using var second = probe.Observe(secondRows.Add);
        var original = probe.Now;

        first.Dispose();
        Assert.True(probe.Watched);
        probe.Record(27);
        Assert.Equal([original], firstRows);
        Assert.Equal([original, probe.Now], secondRows);

        _now += IpcContract.LinkWatchLeaseMs;
        Assert.False(probe.Watched);
        probe.Record(25);
        Assert.Equal(2, secondRows.Count);
    }

    [Fact]
    public async Task LinkWatchPublishesOnlySelectedProbesAndResendsTheLatestReading()
    {
        var name = Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        var accepting = server.WaitForConnectionAsync(ct);
        await client.ConnectAsync(ct).ConfigureAwait(false);
        await accepting.ConfigureAwait(false);
        using var pipe = new PipeConnection(server);
        using var reader = new StreamReader(client);

        var live = new FleetLive();
        var home = Measured();
        var office = Measured();
        var homeControl = Member(home);
        var officeControl = Member(office);
        live.Publish("home", homeControl);
        live.Publish("office", officeControl);
        var single = new AgentControl();
        var checks = Checks(single, live);
        await using var watch = new LinkPipeWatch(pipe.SendAsync, () => true, NullLogger.Instance, ct);
        watch.Replace("one", ["home"], checks.LinkProbe);
        Assert.True(home.Watched);
        Assert.False(office.Watched);
        var initialExpected = new LinkUpdate("one", "home", home.Now);
        var initial = await ReadAsync().ConfigureAwait(false);
        Assert.Equal(initialExpected, initial);

        office.Record(10);
        home.Record(29);
        var changedExpected = new LinkUpdate("one", "home", home.Now);
        var changed = await ReadAsync().ConfigureAwait(false);
        Assert.Equal(changedExpected, changed);

        watch.Replace("two", ["office"], checks.LinkProbe);
        Assert.False(home.Watched);
        Assert.True(office.Watched);
        var switchedExpected = new LinkUpdate("two", "office", office.Now);
        var switched = await ReadAsync().ConfigureAwait(false);
        Assert.Equal(switchedExpected, switched);

        watch.Replace("three", ["office"], checks.LinkProbe);
        var renewedExpected = new LinkUpdate("three", "office", office.Now);
        var renewed = await ReadAsync().ConfigureAwait(false);
        Assert.Equal(renewedExpected, renewed);
        watch.Clear("four");
        Assert.False(office.Watched);

        async Task<LinkUpdate> ReadAsync()
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            Assert.NotNull(line);
            var message = JsonSerializer.Deserialize<IpcEnvelope>(line, IpcJson.Options);
            Assert.NotNull(message);
            Assert.Equal(IpcContract.LinkSampleType, message.Type);
            return Assert.IsType<LinkUpdate>(message.Link);
        }
    }

    // The checks of an agent that runs the tunnel given, or the set given.
    private static CheckService Checks(AgentControl control, FleetLive live)
    {
        return new CheckService(control, null!, null!, null!, live, null!, NullLogger<CheckService>.Instance);
    }

    private static AgentControl Member(LinkLossProbe probe)
    {
        var control = new AgentControl();
        control.SetProbe(probe);
        return control;
    }

    // A probe a few echoes have come back to.
    private LinkLossProbe Measured()
    {
        var probe = new LinkLossProbe(["10.0.0.1"], clock: () => _now);
        for (var i = 0; i < 5; i++)
        {
            _now += LinkLossProbe.WatchedIntervalMs;
            probe.Record(40);
        }

        return probe;
    }
}
