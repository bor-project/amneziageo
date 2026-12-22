using System.Net;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class ServerCacheResetTests : IAsyncLifetime
{
    private const string Config = "[Interface]\nPrivateKey = a\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";
    private const string Office = "office";
    private const string Home = "home";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"ageo-server-cache-{Guid.NewGuid():N}.db");
    private SqliteStateStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_path);
        await _store.InitializeAsync();
    }

    public ValueTask DisposeAsync()
    {
        _store.ClearPool();
        File.Delete(_path);
        File.Delete(_path + "-wal");
        File.Delete(_path + "-shm");
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ManualResetClearsOnlyTheSelectedCacheAndRejectsLateWriters()
    {
        await SeedAsync(Office);
        await SeedAsync(Home);
        var generation = ServerOfferStore.CacheGeneration(_store, Office);
        var transport = await _store.GetConfigTransportAsync(Office);

        await ServerOfferStore.ResetAsync(_store, Office);

        var reopened = new SqliteStateStore(_path);
        Assert.Null(await reopened.GetSettingAsync(ServerOfferStore.Key(Office)));
        Assert.Null(await reopened.GetSettingAsync(ServerOfferStore.EndpointKey(Office)));
        Assert.Null(ServerOfferStore.ReadAddressHint(_store, Office));
        Assert.Null(await ServerOfferStore.EnterCacheWriteAsync(_store, Office, generation));

        Assert.NotNull(await reopened.GetSettingAsync(ServerOfferStore.Key(Home)));
        Assert.NotNull(await reopened.GetSettingAsync(ServerOfferStore.EndpointKey(Home)));
        Assert.NotNull(ServerOfferStore.ReadAddressHint(_store, Home));
        Assert.Equal(Config, await reopened.GetConfigTextAsync(Office));
        Assert.Equal(transport, await reopened.GetConfigTransportAsync(Office));
        reopened.ClearPool();
    }

    [Fact]
    public async Task CurrentRefreshKeepsTheFreshReplyAndInvalidatesEarlierReplies()
    {
        await SeedAsync(Office);
        var point = ConfigServices.Target(Config)!;
        var generation = ServerOfferStore.CacheGeneration(_store, Office);

        Assert.True(await ServerOfferStore.ResetIfCurrentAsync(_store, Office, generation,
            keepFresh: ct => ServerOfferStore.WriteAsync(_store, Office, point, Offer(8447), DateTimeOffset.UtcNow, ct)));

        Assert.Equal(8447, (await ServerOfferStore.ReadAsync(_store, Office)).WebSocketPort);
        Assert.Null(await _store.GetSettingAsync(ServerOfferStore.EndpointKey(Office)));
        Assert.Null(ServerOfferStore.ReadAddressHint(_store, Office));

        var savedLate = false;
        Assert.False(await ServerOfferStore.ResetIfCurrentAsync(_store, Office, generation, keepFresh: _ =>
        {
            savedLate = true;
            return Task.CompletedTask;
        }));
        Assert.False(savedLate);
        Assert.Equal(8447, (await ServerOfferStore.ReadAsync(_store, Office)).WebSocketPort);
    }

    [Fact]
    public async Task RenamingAndRemovingInvalidateRequestsForTheOldName()
    {
        await SeedAsync(Office);
        var original = ServerOfferStore.CacheGeneration(_store, Office);

        await ServerOfferStore.MoveAsync(_store, Office, Home);

        Assert.Null(await ServerOfferStore.EnterCacheWriteAsync(_store, Office, original));
        Assert.False((await ServerOfferStore.ReadAsync(_store, Office, Config)).Ours);
        Assert.True((await ServerOfferStore.ReadAsync(_store, Home, Config)).Ours);

        var renamed = ServerOfferStore.CacheGeneration(_store, Home);
        await ServerOfferStore.ForgetAsync(_store, Home);

        Assert.Null(await ServerOfferStore.EnterCacheWriteAsync(_store, Home, renamed));
        Assert.False((await ServerOfferStore.ReadAsync(_store, Home, Config)).Ours);
    }

    [Fact]
    public async Task ConfigurationPageResetsTheSelectedServer()
    {
        var link = new Link();
        var window = new MainWindowViewModel(link, new UiPreferences(false));
        window.Config.Apply([
            new(Office, "vpn.example:51820", false, ConnectionStatus.Disconnected, []),
            new(Home, "vpn.example:51820", false, ConnectionStatus.Disconnected, []),
        ]);
        window.Config.OpenConfig = Office;

        var reset = window.Config.ResetHelloCacheCommand.ExecuteAsync(null);
        Assert.False(reset.IsCompleted);

        var command = Assert.Single(link.Commands, one => one.Op == IpcContract.OpResetHelloCache);
        Assert.Equal([Office], command.Args);
        window.Config.OpenConfig = Home;
        link.ResetResponse.SetResult(new IpcAck(true, string.Empty));
        await reset;
        Assert.Empty(window.Config.ConfigCacheResetStatus);
    }

    private async Task SeedAsync(string name)
    {
        await _store.SaveConfigAsync(name, Config).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(new ConfigTransport(name, false) { ServicesPort = 9443 }).ConfigureAwait(false);
        await ServerOfferStore.WriteAsync(_store, name, ConfigServices.Target(Config)!, Offer(8446), DateTimeOffset.UtcNow)
            .ConfigureAwait(false);
        await _store.SetSettingAsync(ServerOfferStore.EndpointKey(name), "192.0.2.1").ConfigureAwait(false);
        using var cache = await ServerOfferStore.EnterCacheWriteAsync(_store, name, ServerOfferStore.CacheGeneration(_store, name))
            .ConfigureAwait(false);
        Assert.NotNull(cache);
        ServerOfferStore.KeepAddressHint(_store, name, new ServerOfferStore.AddressHint("underlay", "vpn.example", false, IPAddress.Parse("192.0.2.1")));
    }

    private static ServerOffer Offer(int port) => new("1", "client", new Dictionary<string, JsonElement>
    {
        [ServerOffer.WebSocketFeature] = JsonSerializer.SerializeToElement(new { port }),
    });

    private sealed class Link : IAgentConnection
    {
        public List<IpcCommand> Commands { get; } = [];

        public TaskCompletionSource<IpcAck> ResetResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action? Connected { add { } remove { } }

        public event Action? Disconnected { add { } remove { } }

        public event Action<StatusSnapshot>? SnapshotReceived { add { } remove { } }

        public void Start()
        {
        }

        public void Dispose()
        {
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            Commands.Add(command);
            if (command.Op == IpcContract.OpResetHelloCache)
            {
                return ResetResponse.Task;
            }

            return Task.FromResult(new IpcAck(true, command.Op == IpcContract.OpListSubscriptions ? "[]" : string.Empty));
        }
    }
}
