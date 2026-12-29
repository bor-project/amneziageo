using AmneziaGeo.Cli;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

[Collection("Output")]
public sealed class NamedConnectionCliTests : IDisposable
{
    private readonly BufferConsoleSink _output = new();

    /// <summary>
    /// ctor
    /// </summary>
    public NamedConnectionCliTests()
    {
        Output.Sink = _output;
        Output.Json = false;
        Output.Quiet = false;
    }

    public void Dispose()
    {
        Output.Sink = new SystemConsoleSink();
    }

    [Theory]
    [InlineData(true, Exit.Ok)]
    [InlineData(false, Exit.Failed)]
    public async Task NamedConnectionIsOneRequestEvenOnFailure(bool accepted, int expected)
    {
        var agent = new NamedAgent { Accepted = accepted };
        var result = await StatusCommands.RunAsync(agent, "up", ["Test A"], CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(expected, result);
        Assert.Equal("Test A", agent.Name);
        Assert.Empty(agent.Commands);
    }

    [Fact]
    public async Task SelectionAndUnnamedConnectionRemainIndependent()
    {
        var agent = new NamedAgent();
        var selected = await StatusCommands.RunAsync(agent, "select", ["Test A"], CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(Exit.Ok, selected);
        Assert.Equal([(IpcContract.OpSelectConfig, "Test A")], agent.Commands);
        var started = await StatusCommands.RunAsync(agent, "up", [], CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(Exit.Ok, started);
        Assert.Null(agent.Name);
        Assert.Equal([(IpcContract.OpSelectConfig, "Test A"), (IpcContract.OpSetConnection, "connect")], agent.Commands);
    }

    [Fact]
    public async Task OtherClientsStillSelectBeforeConnecting()
    {
        var agent = new Agent();
        var result = await StatusCommands.RunAsync(agent, "up", ["Test A"], CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(Exit.Ok, result);
        Assert.Equal([(IpcContract.OpSelectConfig, "Test A"), (IpcContract.OpSetConnection, "connect")], agent.Commands);
    }

    private class Agent : IAgentLink
    {
        public event Action<StatusSnapshot>? SnapshotReceived
        {
            add { }
            remove { }
        }

        public StatusSnapshot Snapshot { get; } = new("test", null, []);
        public List<(string Op, string Argument)> Commands { get; } = [];

        public Task<IpcAck> SendAsync(string op, params string[] args)
        {
            var command = (op, args[0]);
            Commands.Add(command);
            var ack = new IpcAck(true, string.Empty);
            return Task.FromResult(ack);
        }
    }

    private sealed class NamedAgent : Agent, INamedConnectionLink
    {
        public bool Accepted { get; init; }
        public string? Name { get; private set; }

        public Task<IpcAck> ConnectNamedAsync(string name)
        {
            Assert.Null(Name);
            Name = name;
            var ack = new IpcAck(Accepted, string.Empty);
            return Task.FromResult(ack);
        }
    }
}
