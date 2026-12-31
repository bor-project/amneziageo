using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task NextConnectUsesTheReissuedPrimaryUnlessTheUserSelectedTheBackup(
        bool xrayFirst,
        bool manual)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Xray.Priority = 0;
        panel.Awg.Priority = 1;
        var config = Config("South", "south.example:51822", "10.0.2.2/32");
        var link = Link(config);
        var backup = new PersonalNode
        {
            Name = "South",
            Protocol = "awg",
            Server = panel.Awg.Server,
            Priority = 2,
            File = link,
        };
        panel.Additional.Add(backup);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var start = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(start.Ack.Ok, start.Ack.Message);

        panel.State = "revoked";
        panel.Version++;
        var withdrawn = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(withdrawn.Ack.Ok, withdrawn.Ack.Message);
        Assert.Empty(_library.Names);

        panel.State = "allowed";
        panel.Version++;
        panel.Xray.Pending = true;
        panel.Awg.Pending = true;
        panel.Xray.Generation = 2;
        panel.Awg.Generation = 2;
        backup.Generation = 2;
        var partial = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(partial.Ack.Ok, partial.Ack.Message);
        var selected = Assert.Single(_library.Names);
        Assert.Equal(backup.Name, selected);

        var invitation = PersonalInvitation.Parse(panel.Invitation);
        var source = (invitation.Issuer, invitation.Subscription);
        var reconnect = new PersonalReconnect(_store, _library);
        reconnect.Recovered(source, backup.Priority);
        var pending = await reconnect.PrimaryAsync(selected, true, ct).ConfigureAwait(false);
        Assert.Null(pending);
        if (manual)
        {
            reconnect.Clear();
        }

        panel.Xray.Pending = false;
        panel.Awg.Pending = false;
        panel.Xray.Priority = xrayFirst ? 0 : 1;
        panel.Awg.Priority = xrayFirst ? 1 : 0;
        panel.Version++;
        var complete = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(complete.Ack.Ok, complete.Ack.Message);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(4, saved.Personal!.AppliedVersion);
        Assert.Equal(4, saved.Personal.ReportedVersion);
        if (xrayFirst)
        {
            var unsupported = await reconnect.PrimaryAsync(selected, false, ct).ConfigureAwait(false);
            Assert.Null(unsupported);
        }

        var primary = xrayFirst ? panel.Xray.Name : panel.Awg.Name;
        var expected = manual ? selected : primary;
        var next = await reconnect.PrimaryAsync(selected, true, ct).ConfigureAwait(false);
        Assert.Equal(expected, next ?? selected);
        reconnect.Clear();
        var explicitChoice = await reconnect.PrimaryAsync(selected, true, ct).ConfigureAwait(false);
        Assert.Null(explicitChoice);
    }

    [Fact]
    public async Task AutomaticFailoverUsesOnlyVerifiedReservesInPriorityOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Awg.Priority = 0;
        panel.Xray.Priority = 2;
        const string backupName = "North-AWG";
        var backupConfig = Config(backupName, "north.example:51822", "10.0.2.2/32");
        var link = Link(backupConfig);
        var backup = new PersonalNode
        {
            Name = backupName,
            Protocol = "awg",
            Server = panel.Awg.Server,
            Priority = 1,
            File = link,
        };
        panel.Additional.Add(backup);

        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var start = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(start.Ack.Ok, start.Ack.Message);
        var reconnect = new PersonalReconnect(_store, _library);

        var both = await reconnect.BackupsAsync(panel.Awg.Name, true, ct).ConfigureAwait(false);
        Assert.Equal([backup.Name, panel.Xray.Name], both.Select(profile => profile.Name));
        var awg = await reconnect.BackupsAsync(panel.Awg.Name, false, ct).ConfigureAwait(false);
        Assert.Equal(backup.Name, Assert.Single(awg).Name);

        var replaced = Config("Independent");
        await _library.EditAsync(backup.Name, replaced, ct).ConfigureAwait(false);
        var remaining = await reconnect.BackupsAsync(panel.Awg.Name, true, ct).ConfigureAwait(false);
        Assert.Equal(panel.Xray.Name, Assert.Single(remaining).Name);
        var highest = await reconnect.BackupsAsync(panel.Xray.Name, true, ct).ConfigureAwait(false);
        Assert.Empty(highest);
    }

    [Fact]
    public async Task AutomaticReconnectRejectsForeignSourcesPendingProfilesAndReusedNames()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var start = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(start.Ack.Ok, start.Ack.Message);
        var invitation = PersonalInvitation.Parse(panel.Invitation);
        var foreign = Guid.NewGuid();
        var other = (invitation.Issuer, Subscription: foreign);
        var reconnect = new PersonalReconnect(_store, _library);
        var backup = panel.Xray.Name;
        reconnect.Recovered(other, panel.Xray.Priority);
        var unrelated = await reconnect.PrimaryAsync(backup, true, ct).ConfigureAwait(false);
        Assert.Null(unrelated);

        var source = (invitation.Issuer, invitation.Subscription);
        reconnect.Recovered(source, panel.Xray.Priority);
        panel.Awg.Pending = true;
        panel.Version++;
        var partial = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(partial.Ack.Ok, partial.Ack.Message);
        Assert.Contains(panel.Awg.Name, _library.Names);
        var stale = await reconnect.PrimaryAsync(backup, true, ct).ConfigureAwait(false);
        Assert.Null(stale);

        panel.Awg.Pending = false;
        panel.Version++;
        var ready = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(ready.Ack.Ok, ready.Ack.Message);
        var restored = await reconnect.PrimaryAsync(backup, true, ct).ConfigureAwait(false);
        Assert.Equal(panel.Awg.Name, restored);
        var local = Config("Independent");
        await _library.EditAsync(panel.Awg.Name, local, ct).ConfigureAwait(false);
        var replaced = await reconnect.PrimaryAsync(backup, true, ct).ConfigureAwait(false);
        Assert.Null(replaced);
    }
}
#pragma warning restore xUnit1030
