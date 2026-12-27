using System.Collections.Concurrent;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class TransportProxyCatalogueActionsTests
{
    private static readonly ProxyReference First = new("a5b67339-b508-4c20-a3c0-6457ea303f59", "first");
    private static readonly ProxyReference Second = First with { Id = "second" };

    [Fact]
    public async Task OpeningChecksTheCurrentDraftDestinationWithoutSelectingOrEnabling()
    {
        var denied = Summary(First with { Id = "denied" }) with { Targets = new(true, [new("other.example", 51820)]) };
        var foreign = Summary(First with { Id = "foreign" }) with { Local = true, OwnerConfig = "other" };
        var agent = new Agent { Summaries = [Summary(First) with { Anonymous = true }, Summary(Second) with { HasToken = true }, denied, foreign] };
        var context = Settings(agent);
        context.SelectFromPicker(Summary(Second), true);
        context.SeedProxyTarget("[Peer]\nEndpoint = draft.example:51823");
        agent.Commands.Clear();
        var catalog = Catalogue(agent, context);

        await CurrentChecks(catalog).ConfigureAwait(false);

        var calls = agent.Commands.Where(one => one.Op == IpcContract.OpProbeTransportProxy).ToArray();
        Assert.Equal(2, calls.Length);
        Assert.All(calls, one => Assert.Equal(["vpn", "draft.example", "51823"], one.Args.Skip(1)));
        Assert.Equal(2, catalog.Items.Count);
        Assert.All(catalog.Items, one => Assert.True(one.Available));
        Assert.Equal(Second, context.SelectedProxyChoice?.Reference);
        Assert.False(context.SelectedProxyEnabled);
        Assert.False(context.IsDirty);
        Assert.DoesNotContain(agent.Commands, one => one.Op is IpcContract.OpSelectTransportProxy or IpcContract.OpSetConnection);
    }

    [Fact]
    public async Task FailedChecksHideAlternativesAndExplainTheEnabledProxy()
    {
        var unknown = First with { Id = "unknown" };
        var summaries = new[] { Summary(First) with { Anonymous = true }, Summary(Second), Summary(unknown) }
            .Select(one => one with { Availability = TransportProxyAvailability.Available }).ToArray();
        var agent = new Agent
        {
            Summaries = summaries,
            Probe = command => Task.FromResult(Reference(command).Id switch
            {
                "first" => Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)),
                "second" => new IpcAck(false, "proxy-auth"),
                _ => Reply(new TransportProxyProbeResult(TransportProxyAvailability.Unknown, "proxy-probe-unsupported")),
            }),
        };
        var context = Settings(agent);
        context.SelectFromPicker(Summary(Second), true);
        context.SelectedProxyEnabled = true;
        agent.Commands.Clear();
        var catalog = Catalogue(agent, context);

        await CurrentChecks(catalog).ConfigureAwait(false);
        catalog.Apply(Snapshot(summaries));

        Assert.Equal([First, Second], catalog.Items.Select(one => one.Reference));
        var approved = catalog.Items[0];
        Assert.True(approved.Available);
        Assert.NotNull(approved.Summary.Checked);
        var used = catalog.Items[1];
        Assert.True(used.Unavailable);
        Assert.Equal(TransportProxyWords.Fault("proxy-auth"), used.Fault);
        Assert.True(catalog.HasDiagnostics);
        Assert.False(catalog.IsDiagnosticsExpanded);
        Assert.Contains("proxy.example:443/unknown", catalog.UnavailableProxyDetails);
        Assert.DoesNotContain("proxy.example:443/second", catalog.UnavailableProxyDetails);
        Assert.Empty(catalog.CatalogueError);
        Assert.Equal(Second, context.SelectedProxyChoice?.Reference);
        Assert.True(context.SelectedProxyEnabled);
        Assert.DoesNotContain(agent.Commands, one => one.Op is IpcContract.OpSelectTransportProxy or IpcContract.OpSetConnection);
        Assert.Contains(agent.Commands, one => one.Op == IpcContract.OpLogClient
            && one.Args[0].Contains(TransportProxyWords.Fault("proxy-auth"), StringComparison.Ordinal));

        used.ToggleSelectedCommand.Execute(null);
        Assert.False(context.SelectedProxyEnabled);
        Assert.Equal(First, Assert.Single(catalog.Items).Reference);
        Assert.Contains("proxy.example:443/second", catalog.UnavailableProxyDetails);
    }

    [Fact]
    public async Task AFailedRunningProxyStaysVisibleUntilTheSessionStops()
    {
        var agent = new Agent
        {
            Summaries = [Summary(First), Summary(Second)],
            Probe = command => Task.FromResult(Reference(command) == First
                ? new IpcAck(false, "proxy-target-denied") : Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available))),
        };
        var context = Settings(agent);
        context.ApplyProxyCatalog(agent.Summaries, Second, true, false);
        context.ApplyRunningProxy(new RunningTransportProxy(First, "vpn.example", 51820), true);
        var catalog = Catalogue(agent, context);

        await CurrentChecks(catalog).ConfigureAwait(false);

        Assert.Equal([First, Second], catalog.Items.Select(one => one.Reference));
        Assert.Equal(TransportProxyWords.Fault("proxy-target-denied"), catalog.Items[0].Fault);
        Assert.False(catalog.Items[0].SelectionEnabled);
        Assert.Empty(catalog.Items[1].Fault);

        context.ApplyRunningProxy(null, false);
        Assert.Equal(Second, Assert.Single(catalog.Items).Reference);
    }

    [Fact]
    public void SelectedProxyDetailsRequireSuccessForTheCurrentDefinition()
    {
        var agent = new Agent
        {
            Summaries = [Summary(First) with { Availability = TransportProxyAvailability.Available, HasToken = true }],
            Probe = _ => Task.FromResult(new IpcAck(false, "proxy-auth")),
        };
        var context = Settings(agent);
        context.ApplyProxyCatalog(agent.Summaries, First, true, true);

        context.StartSelectedProxyChecks();

        Assert.False(context.ShowSelectedProxy);
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        Assert.True(context.SelectedProxyEnabled);
        agent.Probe = _ => Task.FromResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));

        context.ApplyProxyCatalog([agent.Summaries[0] with { DefinitionStamp = "new-credential" }], First, true, true);

        Assert.True(context.ShowSelectedProxy);
        Assert.DoesNotContain(agent.Commands, one => one.Op == IpcContract.OpSelectTransportProxy);
    }

    [Fact]
    public async Task ANewDefinitionDiscardsApprovalUntilItPassesItsOwnCheck()
    {
        var agent = new Agent { Summaries = [Summary(First)] };
        var catalog = Catalogue(agent, Settings(agent));
        await CurrentChecks(catalog).ConfigureAwait(false);
        Assert.True(Assert.Single(catalog.Items).Available);

        var pending = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        agent.Probe = _ => pending.Task;
        catalog.Apply(Snapshot([agent.Summaries[0] with { DefinitionStamp = "changed" }]));

        Assert.Empty(catalog.Items);
        pending.SetResult(new IpcAck(false, "proxy-target-denied"));
        await CurrentChecks(catalog).ConfigureAwait(false);
        Assert.Empty(catalog.Items);
        Assert.Empty(catalog.CatalogueError);

        agent.Probe = _ => Task.FromResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
        await catalog.CheckAllCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Equal(First, Assert.Single(catalog.Items).Reference);
    }

    [Fact]
    public async Task AnImportedConfigurationCanCheckItsExactTargetBeforeSaving()
    {
        var agent = new Agent { Summaries = [Summary(First)] };
        var context = Settings(agent, "");
        var key = Convert.ToBase64String(new byte[32]);
        context.SeedProxyTarget($"[Interface]\nPrivateKey = draft-private\n[Peer]\nPublicKey = {key}\nEndpoint = imported.example:51823");
        var catalog = Catalogue(agent, context);

        await CurrentChecks(catalog).ConfigureAwait(false);

        Assert.Equal(First, Assert.Single(catalog.Items).Reference);
        var probe = Assert.Single(agent.Commands.Where(one => one.Op == IpcContract.OpProbeTransportProxy));
        Assert.Equal(["", "imported.example", "51823", key], probe.Args.Skip(1));
        Assert.DoesNotContain(agent.Commands, one => one.Op == IpcContract.OpSelectTransportProxy);
    }

    [Fact]
    public async Task CheckAllBoundsParallelismAndIgnoresRepeatedStarts()
    {
        var pending = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var peak = 0;
        var agent = new Agent
        {
            Summaries = [Summary(First), Summary(Second), Summary(First with { Id = "third" }), Summary(First with { Id = "fourth" })],
            Probe = async _ =>
            {
                var count = Interlocked.Increment(ref active);
                Interlocked.Exchange(ref peak, Math.Max(Volatile.Read(ref peak), count));
                try
                {
                    return await pending.Task.ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
        };
        var catalog = Catalogue(agent, Settings(agent));
        var check = CurrentChecks(catalog);
        Assert.True(catalog.IsCheckingAll);
        Assert.False(catalog.CanCheckAll);
        Assert.False(catalog.CanRefresh);
        Assert.Empty(catalog.Items);
        Assert.Equal(2, agent.Commands.Count(one => one.Op == IpcContract.OpProbeTransportProxy));

        await catalog.CheckAllCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Equal(2, agent.Commands.Count(one => one.Op == IpcContract.OpProbeTransportProxy));
        pending.SetResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
        await check.ConfigureAwait(false);

        Assert.InRange(peak, 1, 2);
        Assert.Equal(4, agent.Commands.Count(one => one.Op == IpcContract.OpProbeTransportProxy));
        Assert.False(catalog.IsCheckingAll);
        Assert.True(catalog.CanCheckAll);
    }

    [Fact]
    public async Task AChangedDestinationDiscardsPendingAndPreviousChecks()
    {
        var pending = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new Agent { Summaries = [Summary(First)], Probe = command => command.Args[2] == "vpn.example" ? pending.Task : changed.Task };
        var context = Settings(agent);
        agent.Commands.Clear();
        var catalog = Catalogue(agent, context);
        var check = CurrentChecks(catalog);

        context.SeedEndpoint("changed.example:51821");
        var next = CurrentChecks(catalog);
        pending.SetResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
        await check.ConfigureAwait(false);

        Assert.Empty(catalog.Items);
        changed.SetResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
        await next.ConfigureAwait(false);
        Assert.True(Assert.Single(catalog.Items).Available);
        Assert.Contains(agent.Commands, one => one.Op == IpcContract.OpProbeTransportProxy
            && one.Args.Skip(1).SequenceEqual(["vpn", "changed.example", "51821"]));
    }

    [Fact]
    public async Task ASnapshotChangesTheOpenCheckDestinationWithoutDiscardingConfigurationEdits()
    {
        var agent = new Agent { Summaries = [Summary(First), Summary(Second)] };
        var host = new MainWindowViewModel(agent, new UiPreferences(persist: false));
        var entry = new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Disconnected, [],
            TransportProxy: First, TransportProxyChosen: true, TransportProxyEnabled: false);
        host.Config.Apply(new StatusSnapshot("1", null, [entry], [], TransportProxies: agent.Summaries));
        host.Config.OpenConfig = "vpn";
        var context = Assert.IsAssignableFrom<ConfigTransportViewModel>(host.Config.ConfigTransport);
        context.SelectFromPicker(Summary(Second), true);
        context.SelectedProxyEnabled = true;
        context.MtuMode = (int)MtuMode.Custom;
        context.Mtu = "1380";
        host.Proxies.OpenForConfiguration(context);
        await CurrentChecks(host.Proxies).ConfigureAwait(false);
        Assert.Equal(2, host.Proxies.Items.Count);
        Assert.All(host.Proxies.Items, one => Assert.True(one.Available));
        var moved = new StatusSnapshot("1", null, [entry with { Endpoint = "changed.example:51821", TransportProxy = Second, TransportProxyEnabled = true }], [], TransportProxies: agent.Summaries);
        var pending = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        agent.Probe = _ => pending.Task;
        agent.Commands.Clear();

        host.Config.Apply(moved);
        host.Proxies.Apply(moved);

        Assert.Same(context, host.Config.ConfigTransport);
        Assert.Equal(new ProxyDestination("changed.example", 51821), context.ProxyDestination);
        Assert.Equal(Second, context.SelectedProxyChoice?.Reference);
        Assert.True(context.SelectedProxyEnabled);
        Assert.Equal("1380", context.Mtu);
        Assert.True(context.IsDirty);
        var used = Assert.Single(host.Proxies.Items);
        Assert.Equal(Second, used.Reference);
        Assert.False(used.Available);
        Assert.Empty(used.Fault);
        pending.SetResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
        await CurrentChecks(host.Proxies).ConfigureAwait(false);

        var probes = agent.Commands.Where(one => one.Op == IpcContract.OpProbeTransportProxy).ToArray();
        Assert.Equal(2, probes.Select(Reference).Distinct().Count());
        Assert.All(probes, one => Assert.Equal(["vpn", "changed.example", "51821"], one.Args.Skip(1)));
        Assert.DoesNotContain(agent.Commands, one => one.Op is IpcContract.OpSelectTransportProxy or IpcContract.OpSetWebSocket or IpcContract.OpEditConfig);
        context.Revert();
        Assert.Equal(Second, context.SelectedProxyChoice?.Reference);
        Assert.True(context.SelectedProxyEnabled);
        Assert.Equal("1420", context.Mtu);
        Assert.False(context.IsDirty);
        Assert.Equal(new ProxyDestination("changed.example", 51821), context.ProxyDestination);
    }

    [Fact]
    public void AStoredEndpointRefreshPreservesTheExplicitDraftDestination()
    {
        var agent = new Agent { Summaries = [Summary(First)] };
        var context = Settings(agent);
        context.SeedProxyTarget("[Peer]\nEndpoint = draft.example:51823");
        context.SelectFromPicker(Summary(First), true);
        context.SelectedProxyEnabled = true;

        context.RefreshProxyEndpoint("changed.example:51821");

        Assert.Equal(new ProxyDestination("draft.example", 51823), context.ProxyDestination);
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        Assert.True(context.SelectedProxyEnabled);
        Assert.False(context.IsDirty);
    }

    [Fact]
    public async Task LeavingTheCatalogueCancelsItsChecksAndRejectsLateResultsInAnotherContext()
    {
        var pending = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new Agent
        {
            Summaries = [Summary(First)],
            Probe = command => command.Args[1] == "vpn" ? pending.Task : Task.FromResult(new IpcAck(false, "proxy-auth")),
        };
        var catalog = Catalogue(agent, Settings(agent));
        var check = CurrentChecks(catalog);

        catalog.LeaveSection();
        await check.ConfigureAwait(false);
        catalog.OpenForConfiguration(Settings(agent, "other", "other.example:51821"));
        await CurrentChecks(catalog).ConfigureAwait(false);
        pending.SetResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));

        Assert.Equal("other", catalog.ConfigurationName);
        Assert.False(catalog.IsCheckingAll);
        Assert.Empty(catalog.Items);
    }

    [Fact]
    public async Task RefreshAwaitsHelloAndPreservesTheDraftSelectionAndLocalRecords()
    {
        var local = Summary(First with { Id = "local" }) with { Local = true, OwnerConfig = "vpn" };
        var pending = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new Agent { Summaries = [Summary(First), Summary(Second), local], RefreshReply = pending.Task };
        var context = Settings(agent);
        context.SelectFromPicker(Summary(Second), true);
        var catalog = Catalogue(agent, context);
        await CurrentChecks(catalog).ConfigureAwait(false);
        agent.Commands.Clear();
        var refresh = catalog.RefreshCommand.ExecuteAsync(null);
        Assert.True(catalog.IsRefreshing);
        Assert.False(catalog.CanRefresh);
        await catalog.RefreshCommand.ExecuteAsync(null).ConfigureAwait(false);
        var request = Assert.Single(agent.Commands.Where(one => one.Op == IpcContract.OpAskServers));
        Assert.Equal(["vpn"], request.Args);

        pending.SetResult(Reply<IReadOnlyList<TransportProxySummary>>([Summary(First), Summary(Second), local, Summary(First with { Id = "new" })]));
        await refresh.ConfigureAwait(false);
        await CurrentChecks(catalog).ConfigureAwait(false);

        Assert.Equal(4, catalog.Items.Count);
        Assert.Equal(4, agent.Commands.Count(one => one.Op == IpcContract.OpProbeTransportProxy));
        Assert.Contains(catalog.Items, one => one.Reference == local.Reference);
        Assert.Equal(Second, context.SelectedProxyChoice?.Reference);
        Assert.False(context.SelectedProxyEnabled);
        Assert.False(context.IsDirty);
        Assert.DoesNotContain(agent.Commands, one => one.Op is IpcContract.OpRefreshSubscription or IpcContract.OpSelectTransportProxy);
        Assert.False(catalog.IsRefreshing);
        Assert.True(catalog.CanRefresh);
    }

    [Fact]
    public async Task FailedCatalogueRefreshStillRechecksReachabilityAndPreservesTheSelection()
    {
        var failedRefresh = new IpcAck(false, "proxy-refresh-failed");
        using var agent = new Agent { Summaries = [Summary(First), Summary(Second)], RefreshReply = Task.FromResult(failedRefresh) };
        var context = Settings(agent);
        var selected = Summary(First);
        context.SelectFromPicker(selected, true);
        context.SelectedProxyEnabled = true;
        var catalog = Catalogue(agent, context);
        await CurrentChecks(catalog).ConfigureAwait(false);
        Assert.Equal(2, catalog.Items.Count);

        agent.Commands.Clear();
        var unreachable = Reply(new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, "proxy-no-answer"));
        var available = Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available));
        agent.Probe = command =>
        {
            var reference = Reference(command);
            return Task.FromResult(reference == Second ? unreachable : available);
        };
        await catalog.RefreshCommand.ExecuteAsync(null).ConfigureAwait(false);

        Assert.Equal(2, agent.Commands.Count(one => one.Op == IpcContract.OpProbeTransportProxy));
        Assert.Equal(First, Assert.Single(catalog.Items).Reference);
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        Assert.True(context.SelectedProxyEnabled);
        Assert.Empty(catalog.CatalogueError);
        Assert.Contains(agent.Commands, one => one.Op == IpcContract.OpLogClient && one.Args[0].Contains("(vpn)", StringComparison.Ordinal));

        agent.Probe = _ => Task.FromResult(available);
        await catalog.RefreshCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Equal(2, catalog.Items.Count);
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        Assert.DoesNotContain(agent.Commands, one => one.Op is IpcContract.OpRefreshSubscription or IpcContract.OpSelectTransportProxy);
    }

    [Fact]
    public async Task ARefreshReplyCannotPopulateANewConfigurationContext()
    {
        var pending = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new Agent { Summaries = [Summary(First)], RefreshReply = pending.Task };
        var catalog = Catalogue(agent, Settings(agent));
        await CurrentChecks(catalog).ConfigureAwait(false);
        var refresh = catalog.RefreshCommand.ExecuteAsync(null);
        catalog.OpenForConfiguration(Settings(agent, "other"));
        await refresh.ConfigureAwait(false);
        await CurrentChecks(catalog).ConfigureAwait(false);
        pending.SetResult(Reply<IReadOnlyList<TransportProxySummary>>([Summary(Second)]));

        Assert.Equal("other", catalog.ConfigurationName);
        Assert.Equal(First, Assert.Single(catalog.Items).Reference);
        Assert.False(catalog.IsRefreshing);
        Assert.Empty(catalog.CatalogueError);
    }

    [Fact]
    public async Task ARequestedEditorCheckShowsTheFailureAndHidesTheSavedCard()
    {
        var agent = new Agent { Summaries = [Summary(First)] };
        var context = Settings(agent);
        agent.Commands.Clear();
        var catalog = Catalogue(agent, context);
        await CurrentChecks(catalog).ConfigureAwait(false);
        await catalog.OpenCardCommand.ExecuteAsync(Assert.Single(catalog.Items)).ConfigureAwait(false);
        agent.Probe = _ => Task.FromResult(new IpcAck(false, "proxy-auth"));

        await catalog.ProbeCommand.ExecuteAsync(null).ConfigureAwait(false);

        Assert.Null(context.SelectedProxyChoice?.Reference);
        Assert.False(context.SelectedProxyEnabled);
        Assert.Equal(TransportProxyWords.Fault("proxy-auth"), catalog.Editor!.StatusMessage);
        catalog.TryNavigateBack();
        catalog.Apply(Snapshot(agent.Summaries));
        Assert.Empty(catalog.Items);
        Assert.Empty(catalog.CatalogueError);
    }

    [Fact]
    public async Task PartialRefreshAppliesFreshItemsAndLogsTheFailedSourceWithoutChangingTheDraft()
    {
        var result = new ProxyCatalogRefreshResult([Summary(First), Summary(Second)],
            [new ProxyCatalogRefreshFailure("other-profile", "hello-auth")]);
        var agent = new Agent
        {
            Summaries = [Summary(First)],
            RefreshReply = Task.FromResult(new IpcAck(false, JsonSerializer.Serialize(result, IpcJson.Options))),
        };
        var context = Settings(agent);
        context.SelectFromPicker(Summary(First), true);
        context.SelectedProxyEnabled = true;
        agent.Commands.Clear();
        var catalog = Catalogue(agent, context);

        await catalog.RefreshCommand.ExecuteAsync(null).ConfigureAwait(false);
        await CurrentChecks(catalog).ConfigureAwait(false);

        Assert.Equal(2, catalog.Items.Count);
        Assert.Empty(catalog.CatalogueError);
        Assert.True(catalog.HasRefreshFailures);
        Assert.False(catalog.IsDiagnosticsExpanded);
        Assert.Contains("other-profile", catalog.RefreshFailureDetails);
        Assert.Contains(TransportProxyWords.Fault("hello-auth"), catalog.RefreshFailureDetails);
        Assert.Contains(agent.Commands, one => one.Op == IpcContract.OpLogClient
            && one.Args[0].Contains("(other-profile)", StringComparison.Ordinal)
            && one.Args[0].Contains(TransportProxyWords.Fault("hello-auth"), StringComparison.Ordinal));
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        Assert.True(context.SelectedProxyEnabled);
        Assert.DoesNotContain(agent.Commands, one => one.Op is IpcContract.OpRefreshSubscription or IpcContract.OpSelectTransportProxy);
        Assert.True(catalog.CanRefresh);

        catalog.IsDiagnosticsExpanded = true;
        agent.RefreshReply = Task.FromResult(Reply(result.Items));
        await catalog.RefreshCommand.ExecuteAsync(null).ConfigureAwait(false);

        Assert.False(catalog.HasDiagnostics);
        Assert.False(catalog.IsDiagnosticsExpanded);
        Assert.Empty(catalog.RefreshFailureDetails);
    }

    [Fact]
    public async Task MalformedRefreshFailureKeepsTheCurrentList()
    {
        var agent = new Agent { Summaries = [Summary(First)], RefreshReply = Task.FromResult(new IpcAck(false, "{\"failures\":[")) };
        var catalog = Catalogue(agent, Settings(agent));

        await catalog.RefreshCommand.ExecuteAsync(null).ConfigureAwait(false);
        await CurrentChecks(catalog).ConfigureAwait(false);

        Assert.Equal(First, Assert.Single(catalog.Items).Reference);
        Assert.Empty(catalog.CatalogueError);
        Assert.Contains(agent.Commands, one => one.Op == IpcContract.OpLogClient && one.Args[0].Contains("(vpn)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PriorityMovesTheEnabledProxyAndPreservesTheOtherEntries()
    {
        var third = First with { Id = "third" };
        var disabled = First with { Id = "disabled" };
        using var agent = new Agent { Summaries = [Summary(First), Summary(Second), Summary(third), Summary(disabled)] };
        var context = Settings(agent);
        var plan = new ProxyFailoverPlan(true, true, [First, disabled, Second, third], [disabled], [third]);
        context.ApplyProxyPlan(plan);
        var catalogue = Catalogue(agent, context);
        await CurrentChecks(catalogue).ConfigureAwait(false);
        var card = Assert.Single(catalogue.Items, item => item.Reference == third);

        Assert.Equal([1, 2, 3], catalogue.PriorityChoices().Select(choice => choice.Slot));
        await catalogue.SetPriorityAsync(card, TunnelRoles.Lead).ConfigureAwait(false);

        var command = Assert.Single(agent.Commands, item => item.Op == IpcContract.OpProxyFailover);
        var saved = JsonSerializer.Deserialize<ProxyFailoverPlan>(command.Args[1], IpcJson.Options);
        Assert.NotNull(saved);
        Assert.Equal([third, disabled, First, Second], saved.Order);
        Assert.Equal(plan.Disabled, saved.Disabled);
        Assert.Equal(plan.Manual, saved.Manual);
        Assert.True(saved.Enabled);
        Assert.True(card.IsPrimary);
        Assert.False(Assert.Single(catalogue.Items, item => item.Reference == disabled).HasPriority);

        var reopenedContext = Settings(agent);
        reopenedContext.ApplyProxyPlan(saved);
        catalogue.OpenForConfiguration(reopenedContext);
        await CurrentChecks(catalogue).ConfigureAwait(false);
        Assert.Equal(third, Assert.Single(catalogue.Items, item => item.IsPrimary).Reference);
    }

    [Fact]
    public async Task ProxyLampFollowsTheRunningTransportOfTheOpenConfiguration()
    {
        using var agent = new Agent { Summaries = [Summary(First), Summary(Second)] };
        var context = Settings(agent);
        var plan = new ProxyFailoverPlan(true, true, [First, Second], [], []);
        context.ApplyProxyPlan(plan);
        var catalogue = Catalogue(agent, context);
        await CurrentChecks(catalogue).ConfigureAwait(false);
        var firstProxy = new RunningTransportProxy(First, "vpn.example", 51820);
        var secondProxy = new RunningTransportProxy(Second, "other.example", 51820);
        var vpn = new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Connected, [],
            TransportProxy: First, RunningTransport: firstProxy);
        var other = new ConfigEntry("other", "other.example:51820", false, ConnectionStatus.Connected, [],
            TransportProxy: Second, RunningTransport: secondProxy);
        var snapshot = Snapshot(agent.Summaries);

        catalogue.Apply(snapshot with { Configs = [vpn, other] });
        Assert.Equal(First, Assert.Single(catalogue.Items, item => item.IsInUse).Reference);

        catalogue.Apply(snapshot with { Configs = [vpn with { RunningTransport = secondProxy }, other] });
        var reserve = Assert.Single(catalogue.Items, item => item.IsInUse);
        Assert.Equal(Second, reserve.Reference);
        Assert.False(reserve.IsPrimary);

        catalogue.Apply(snapshot with { Configs = [vpn with { RunningTransport = null }, other] });
        Assert.DoesNotContain(catalogue.Items, item => item.IsInUse);
        catalogue.Apply(snapshot with { Configs = [vpn with { Status = ConnectionStatus.Disconnected }, other] });
        Assert.DoesNotContain(catalogue.Items, item => item.IsInUse);

        var otherContext = Settings(agent, "other", "other.example:51820");
        otherContext.ApplyProxyPlan(plan);
        catalogue.OpenForConfiguration(otherContext);
        await CurrentChecks(catalogue).ConfigureAwait(false);
        Assert.Equal(Second, Assert.Single(catalogue.Items, item => item.IsInUse).Reference);
    }

    private static ConfigTransportViewModel Settings(Agent agent, string name = "vpn", string endpoint = "vpn.example:51820")
    {
        var context = new ConfigTransportViewModel(agent, name, false, 1420, false, endpoint: endpoint);
        context.ApplyProxyCatalog(agent.Summaries, null, true, false);
        return context;
    }

    private static TransportProxiesViewModel Catalogue(Agent agent, ConfigTransportViewModel context)
    {
        var host = new MainWindowViewModel(agent, new UiPreferences(persist: false));
        host.Proxies.OpenForConfiguration(context);
        return host.Proxies;
    }

    private static Task CurrentChecks(TransportProxiesViewModel catalog) =>
        Assert.IsAssignableFrom<Task>(catalog.CheckAllCommand.ExecutionTask).WaitAsync(TimeSpan.FromSeconds(5));

    private static TransportProxySummary Summary(ProxyReference reference) => new(reference, "front", "websocket", "proxy.example", 443,
        reference.Id, false, ["source.example"], DefinitionStamp: reference.Id + "-initial");

    private static StatusSnapshot Snapshot(IReadOnlyList<TransportProxySummary> summaries) => new("1", null,
        [new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Disconnected, [])], [], TransportProxies: summaries);

    private static ProxyReference Reference(IpcCommand command) => JsonSerializer.Deserialize<ProxyReference>(command.Args[0], IpcJson.Options)!;
    private static IpcAck Reply<T>(T value) => new(true, JsonSerializer.Serialize(value, IpcJson.Options));

    private sealed class Agent : IAgentConnection
    {
        public ConcurrentQueue<IpcCommand> Commands { get; } = new();
        public IReadOnlyList<TransportProxySummary> Summaries { get; init; } = [];
        public Task<IpcAck>? RefreshReply { get; set; }
        public Func<IpcCommand, Task<IpcAck>> Probe { get; set; } = _ => Task.FromResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
        public event Action? Connected { add { } remove { } }
        public event Action? Disconnected { add { } remove { } }
        public event Action<StatusSnapshot>? SnapshotReceived { add { } remove { } }
        public void Start() { }
        public void Dispose() { }
        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            Commands.Enqueue(command);
            return command.Op switch
            {
                IpcContract.OpListTransportProxies => Task.FromResult(Reply(Summaries)),
                IpcContract.OpProxyFailover when command.Args.Count is 2 or 3 => Task.FromResult(new IpcAck(true, command.Args[1])),
                IpcContract.OpAskServers => RefreshReply ?? Task.FromResult(Reply(Summaries)),
                IpcContract.OpProbeTransportProxy => Probe(command),
                _ => Task.FromResult(new IpcAck(true, "")),
            };
        }
    }
}
