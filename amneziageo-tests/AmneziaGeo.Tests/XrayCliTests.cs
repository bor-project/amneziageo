using AmneziaGeo.Cli;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

[Collection("Output")]
public sealed class XrayCliTests : IDisposable
{
    private readonly BufferConsoleSink _console = new();

    /// <summary>
    /// ctor
    /// </summary>
    public XrayCliTests()
    {
        Output.Sink = _console;
        Output.Json = false;
        Output.Quiet = false;
    }

    public void Dispose()
    {
        Output.Sink = new SystemConsoleSink();
        Output.Json = false;
        TextInput.StandardInput = null;
    }

    [Theory]
    [InlineData("--link", "trojan://A%40%2B@node.example:443?security=tls&ag-hello=bad#Test")]
    [InlineData("--link", "vmess://eyJ2IjoiMiIsImFkZCI6Im5vZGUuZXhhbXBsZSIsInBvcnQiOjQ0MywiaWQiOiIyNDUwN2U2NS1hMDExLTQ4OGYtOGZmMS1mOGE5NjA1MzQ3NzcifQ==")]
    [InlineData("--text", """{"outbounds":[{"protocol":"trojan","settings":{"address":"node.example","port":443,"password":"demo"}}]}""")]
    public async Task ConfigImportPassesOriginalPayloadToAgentAndLinkRequestsExplicitExport(
        string flag,
        string text)
    {
        var link = new Agent();
        var input = new[] { "import", "test", flag, text };
        var result = await ConfigCommands.RunAsync(link, input).ConfigureAwait(false);
        Assert.Equal(Exit.Ok, result);
        Assert.Equal(IpcContract.OpImportConfig, link.Op);
        Assert.Equal(text, link.Text);
        var notice = _console.ToString();
        Assert.DoesNotContain(text, notice, StringComparison.Ordinal);

        var show = await ConfigCommands.RunAsync(link, ["show", "test"]).ConfigureAwait(false);
        Assert.Equal(Exit.Ok, show);
        Assert.Equal(IpcContract.OpGetConfig, link.Op);
        Assert.Single(link.Arguments);

        var exported = await ConfigCommands.RunAsync(link, ["link", "test"]).ConfigureAwait(false);
        Assert.Equal(Exit.Ok, exported);
        Assert.Equal(IpcContract.OpGetConfig, link.Op);
        Assert.Equal(IpcContract.ExportLink, link.Arguments[1]);
        var output = _console.ToString();
        Assert.Contains(text, output, StringComparison.Ordinal);
        Assert.DoesNotContain("vpn://", output, StringComparison.Ordinal);
    }

    private sealed class Agent : IAgentLink
    {
        public event Action<StatusSnapshot>? SnapshotReceived
        {
            add { }
            remove { }
        }

        public StatusSnapshot Snapshot { get; } = new("test", null, []);
        public string Op { get; private set; } = string.Empty;
        public string Text { get; private set; } = string.Empty;
        public string[] Arguments { get; private set; } = [];

        public Task<IpcAck> SendAsync(string op, params string[] args)
        {
            Op = op;
            Arguments = args;
            if (op == IpcContract.OpImportConfig)
            {
                Text = args[1];
            }

            var response = op == IpcContract.OpGetConfig ? Text : string.Empty;
            var ack = new IpcAck(true, response);
            return Task.FromResult(ack);
        }
    }
}
