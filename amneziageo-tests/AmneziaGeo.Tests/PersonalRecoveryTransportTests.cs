using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Geo;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class PersonalRecoveryTransportTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheWithdrawnSubscriptionCanUseAdapterDns(bool multi)
    {
        var mode = new AgentMode { MultiServer = multi };
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var control = new AgentControl();
        var source = (Guid.NewGuid(), Guid.NewGuid());
        var other = (source.Item1, Guid.NewGuid());
        var ct = TestContext.Current.CancellationToken;
        var queries = new List<string>();
        var channel = new PersonalRecoveryTransport(mode, fleet, control, ResolveAsync);
        using var panel = new TlsPanel("panel.example", "ok");
        using var client = new HttpClient();
        var log = NullLogger<GeoHttp>.Instance;
        using var http = new GeoHttp(client, log, Unavailable, [panel.Root]) { RecoveryTransport = channel };
        var endpoint = $"https://panel.example:{panel.Port}/sub";
        await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(source)).ConfigureAwait(false);
        if (multi)
        {
            var guarded = new HashSet<string> { "main" };
            fleet.SetOrder(["main"]);
            fleet.Add("main");
            fleet.Withdraw(["main"], [], guarded, source);
        }
        else
        {
            control.SetTarget("main");
            control.SetRunning(true);
            control.SetConnected(true, "main");
            control.Withdraw("main", null, true, source);
        }

        await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(other)).ConfigureAwait(false);
        await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(null)).ConfigureAwait(false);
        await SendAsync(source).ConfigureAwait(false);
        Assert.Equal("panel.example", panel.ServerName);
        fleet.TakeAllDown();
        control.SetRunning(false);
        await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(source)).ConfigureAwait(false);
        Assert.Equal(["panel.example"], queries);
        Assert.Equal(1, panel.Served);

        async Task SendAsync((Guid Issuer, Guid Subscription)? owner)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            using var response = await http.ReadSubscriptionAsync(request, string.Empty, ct, source: owner).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }

        Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            queries.Add(host);
            var answers = new[] { IPAddress.Loopback };
            return Task.FromResult<IReadOnlyList<IPAddress>>(answers);
        }

        static ValueTask<Stream> Unavailable(SocketsHttpConnectionContext context, CancellationToken token)
        {
            const int error = (int)SocketError.HostNotFound;
            throw new SocketException(error);
        }
    }
}
