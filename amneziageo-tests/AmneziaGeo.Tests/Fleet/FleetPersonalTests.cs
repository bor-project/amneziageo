using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetPersonalTests
{
    [Theory]
    [InlineData("awg", "xray")]
    [InlineData("xray", "awg")]
    public void WithdrawalSwitchesAnActiveCarrierOnce(string first, string backup)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var guarded = new HashSet<string> { first };
        fleet.SetOrder([first, backup]);
        fleet.Add(first);
        var withdrawn = new PersonalSlot(first, 1, null);
        var replacement = new PersonalSlot(backup, 2, null);
        var changed = fleet.Withdraw([first], [withdrawn, replacement], guarded);

        Assert.True(changed);
        Assert.Equal(backup, fleet.Carrier);
        Assert.Equal([backup], fleet.Wanted);
        Assert.True(fleet.HoldingWithdrawal);

        var duplicate = fleet.Withdraw([first], [replacement], guarded);
        Assert.False(duplicate);
        fleet.ReplacementReady();
        Assert.False(fleet.HoldingWithdrawal);
        Assert.Equal([backup], fleet.Wanted);
    }

    [Fact]
    public void SimultaneousWithdrawalsSkipNeutralAndHoldUntilManualDisconnect()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var guarded = new HashSet<string> { "awg", "xray" };
        fleet.SetOrder(["awg", "xray", "local", "other"]);
        fleet.SetRole("local", TunnelRoles.Neutral);
        fleet.Add("awg");
        fleet.Add("xray");
        var revoked = new PersonalSlot("xray", 1, null);
        var neutral = new PersonalSlot("local", null, null);
        fleet.Withdraw(["awg", "xray"], [revoked, neutral], guarded);
        fleet.ReplacementReady();

        Assert.Null(fleet.Carrier);
        Assert.Empty(fleet.Wanted);
        Assert.True(fleet.HoldingWithdrawal);
        var stopped = fleet.TakeAllDown();
        Assert.True(stopped);
        Assert.False(fleet.HoldingWithdrawal);
        Assert.Empty(fleet.Resume);
    }

    [Fact]
    public void RemovingInactiveProfilesDoesNotConnectOrDisturbUnrelatedTunnels()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var guarded = new HashSet<string> { "xray", "awg" };
        fleet.SetOrder(["home", "xray", "awg", "reserve"]);
        fleet.Add("home");
        fleet.Add("xray");
        var reserve = new PersonalSlot("reserve", 1, null);
        fleet.Withdraw(["xray"], [reserve], guarded);

        Assert.Equal("home", fleet.Carrier);
        Assert.Equal(["home"], fleet.Wanted);
        Assert.False(fleet.HoldingWithdrawal);

        fleet.Add("awg");
        fleet.TakeAllDown();
        fleet.Withdraw(["awg"], [reserve], guarded);
        Assert.Empty(fleet.Wanted);
        Assert.Equal(["home"], fleet.Resume);
        Assert.False(fleet.HoldingWithdrawal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DelayedReplacementRequiresTheOriginalHoldAndSource(bool disconnect)
    {
        var source = (Guid.NewGuid(), Guid.NewGuid());
        var other = (source.Item1, Guid.NewGuid());
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var guarded = new HashSet<string> { "awg" };
        fleet.SetOrder(["awg"]);
        fleet.Add("awg");
        fleet.Withdraw(["awg"], [], guarded, source);
        if (disconnect)
        {
            fleet.TakeAllDown();
        }

        var disabled = new PersonalSlot("off", 1, 0);
        var next = new PersonalSlot("xray", 2, null);
        fleet.Recommend([disabled, next]);
        var unrelated = fleet.ResumeBackup(other, [next]);
        var neutral = fleet.ResumeBackup(source, [disabled]);
        var resumed = fleet.ResumeBackup(source, [disabled, next]);
        var expected = disconnect ? null : "xray";

        Assert.False(unrelated);
        Assert.False(neutral);
        Assert.NotEqual(disconnect, resumed);
        Assert.Equal(expected, fleet.Carrier);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReissuedProfilesRestoreTheRequestedSetAcrossPartialOffers(bool partial)
    {
        var source = (Guid.NewGuid(), Guid.NewGuid());
        var other = (source.Item1, Guid.NewGuid());
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var guarded = new HashSet<string> { "xray", "a", "c", "off" };
        var main = new PersonalSlot("xray", 0, null);
        var first = new PersonalSlot("a", 1, null);
        var last = new PersonalSlot("c", 2, null);
        var stopped = new PersonalSlot("off", 3, null);
        var all = new[] { main, first, last, stopped };
        fleet.Recommend(all);
        fleet.Add("xray");
        fleet.Add("a");
        fleet.Add("c");
        fleet.Add("off");
        fleet.Remove("off");
        fleet.Withdraw(["xray", "a", "c", "off"], [], guarded, source);

        var unrelated = fleet.ResumeBackup(other, all);
        Assert.False(unrelated);
        fleet.Recommend([stopped]);
        var dormant = fleet.ResumeBackup(source, [stopped]);
        Assert.False(dormant);
        Assert.Empty(fleet.Wanted);
        if (partial)
        {
            fleet.Recommend([last, stopped]);
            var early = fleet.ResumeBackup(source, [last, stopped]);
            Assert.True(early);
            Assert.Equal(["c"], fleet.Wanted);
            fleet.ReplacementReady();
            Assert.False(fleet.HoldingWithdrawal);
            Assert.True(fleet.AwaitingProfiles);
        }

        fleet.Recommend(all);
        var resumed = fleet.ResumeBackup(source, all);
        Assert.True(resumed);
        fleet.ReplacementReady();
        Assert.False(fleet.AwaitingProfiles);
        var requested = fleet.Wanted.Order().ToArray();
        Assert.Equal(["a", "c", "xray"], requested);
        Assert.Equal("xray", fleet.Carrier);
        var duplicate = fleet.ResumeBackup(source, all);
        Assert.False(duplicate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisconnectDuringPartialRecoveryCancelsTheRest(bool allDown)
    {
        var source = (Guid.NewGuid(), Guid.NewGuid());
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var guarded = new HashSet<string> { "main", "backup" };
        var main = new PersonalSlot("main", 0, null);
        var backup = new PersonalSlot("backup", 1, null);
        fleet.Recommend([main, backup]);
        fleet.Add("main");
        fleet.Add("backup");
        fleet.Withdraw(["main", "backup"], [], guarded, source);
        fleet.Recommend([backup]);
        fleet.ResumeBackup(source, [backup]);
        fleet.ReplacementReady();
        if (allDown)
        {
            fleet.TakeAllDown();
        }
        else
        {
            fleet.Remove("backup");
        }

        fleet.Recommend([main, backup]);
        var resumed = fleet.ResumeBackup(source, [main, backup]);
        Assert.False(resumed);
        Assert.Empty(fleet.Wanted);
        Assert.False(fleet.AwaitingProfiles);
    }

    [Fact]
    public void PendingProfilesRespectAnIndividualStopAfterPartialRecovery()
    {
        var source = (Guid.NewGuid(), Guid.NewGuid());
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var guarded = new HashSet<string> { "main", "backup", "pending" };
        var main = new PersonalSlot("main", 0, null);
        var backup = new PersonalSlot("backup", 1, null);
        var pending = new PersonalSlot("pending", 2, null);
        var all = new[] { main, backup, pending };
        fleet.Recommend(all);
        fleet.Add("main");
        fleet.Add("backup");
        fleet.Add("pending");
        fleet.Withdraw(["main", "backup", "pending"], [], guarded, source);
        fleet.Recommend([backup]);
        fleet.ResumeBackup(source, [backup]);
        fleet.ReplacementReady();
        fleet.Remove("pending");
        fleet.Recommend(all);
        fleet.ResumeBackup(source, all);
        var requested = fleet.Wanted.Order().ToArray();
        Assert.Equal(["backup", "main"], requested);
        Assert.False(fleet.AwaitingProfiles);
        Assert.Equal("main", fleet.Carrier);
    }

    [Fact]
    public void ReorderedReservesChangeCarrierWithoutChangingUnrelatedTunnels()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var initial = new[] { "A", "other", "B", "C" };
        fleet.SetOrder(initial);
        var main = new PersonalSlot("A", 0, null);
        var reserve = new PersonalSlot("B", 2, null);
        var third = new PersonalSlot("C", 1, null);
        fleet.Add("B");
        fleet.Add("C");
        fleet.Recommend([main, third, reserve]);
        Assert.Equal(["A", "other", "C", "B"], fleet.Order);
        Assert.Equal("C", fleet.Carrier);
        var local = third with { LocalSlot = 3 };
        var promoted = reserve with { Priority = 0 };
        var demoted = main with { Priority = 2 };
        fleet.Recommend([promoted, local, demoted]);
        Assert.Equal(["B", "other", "C", "A"], fleet.Order);
        Assert.Equal("B", fleet.Carrier);
        Assert.Equal(["B", "C"], fleet.Wanted);
        var repeated = fleet.Recommend([promoted, local, demoted]);
        Assert.False(repeated);
        fleet.SetOrder(["C", "A"]);
        Assert.Equal("C", fleet.Primary);
        Assert.Equal("C", fleet.Carrier);
    }

    [Fact]
    public void LocalSlotsSurviveTemplateReorderWithdrawalAndReissue()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        fleet.SetOrder(["home", "awg", "work", "xray"]);
        var awg = new PersonalSlot("awg", 2, null);
        var xray = new PersonalSlot("xray", 1, null);
        var disabled = new PersonalSlot("disabled", null, null);
        fleet.Recommend([awg, xray, disabled]);
        Assert.Equal(["home", "xray", "work", "awg", "disabled"], fleet.Order);
        var role = fleet.RoleOf("disabled");
        Assert.Equal(TunnelRoles.Neutral, role);
        var duplicate = fleet.Recommend([awg, xray, disabled]);
        Assert.False(duplicate);

        var local = awg with { LocalSlot = 1 };
        var neutral = xray with { LocalSlot = 0 };
        fleet.Recommend([neutral, disabled, local]);
        var guarded = new HashSet<string>();
        fleet.Withdraw(["awg", "xray"], [], guarded);
        fleet.Recommend([neutral, disabled, local]);

        var slot = fleet.Slot("xray");
        Assert.Equal(0, slot);
        Assert.Equal("awg", fleet.Primary);
        Assert.Empty(fleet.Wanted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SingleTunnelHonorsTrafficHoldAfterHandshakeLoss(bool hold)
    {
        var control = new AgentControl();
        control.SetTarget("xray");
        control.SetRunning(true);
        control.SetConnected(true, "xray");
        control.SetConnected(false);
        control.Withdraw("xray", null, hold);

        Assert.Null(control.Target);
        Assert.Equal(hold, control.Running);
        Assert.Equal(hold, control.HoldingWithdrawal);
        control.SetRunning(false);
        Assert.False(control.HoldingWithdrawal);
    }

    [Fact]
    public void StoppingTheReplacementCardCancelsAutomaticRecovery()
    {
        var source = (Guid.NewGuid(), Guid.NewGuid());
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var guarded = new HashSet<string> { "awg" };
        var backup = new PersonalSlot("xray", 1, null);
        fleet.SetOrder(["awg", "xray"]);
        fleet.Add("awg");
        fleet.Withdraw(["awg"], [backup], guarded, source);
        Assert.True(fleet.HoldingWithdrawal);

        fleet.Remove("xray");
        var resumed = fleet.ResumeBackup(source, [backup]);

        Assert.False(resumed);
        Assert.False(fleet.HoldingWithdrawal);
        Assert.Empty(fleet.Wanted);
    }

    [Fact]
    public void FirstTemplatePreservesExistingUnrelatedConfigOrder()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var awg = new PersonalSlot("awg", 2, null);
        var xray = new PersonalSlot("xray", 1, null);

        fleet.Recommend([awg, xray], ["home", "work", "awg", "xray"]);

        Assert.Equal(["home", "work", "xray", "awg"], fleet.Order);
        Assert.Equal("home", fleet.Primary);
    }

    [Fact]
    public void WithdrawalUsesTheNewTemplateBeforePromotingAReserve()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        fleet.SetOrder(["home", "old", "new", "manual"]);
        fleet.Place("new", 0);
        fleet.Add("home");
        var guarded = new HashSet<string> { "home" };
        var old = new PersonalSlot("old", null, null);
        var next = new PersonalSlot("new", 2, null);
        var manual = new PersonalSlot("manual", 1, 0);

        fleet.Withdraw(["home"], [old, manual, next], guarded);

        var single = PersonalPriorities.First([old, manual, next]);
        Assert.Equal("new", single);
        Assert.Equal("new", fleet.Carrier);
        Assert.Equal(["new"], fleet.Wanted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SingleTunnelResumesOnlyAnUninterruptedHold(bool disconnect)
    {
        var source = (Guid.NewGuid(), Guid.NewGuid());
        var other = (Guid.NewGuid(), source.Item2);
        var control = new AgentControl();
        control.SetTarget("xray");
        control.SetRunning(true);
        control.SetConnected(true, "xray");
        control.Withdraw("xray", null, true, source);
        if (disconnect)
        {
            control.SetRunning(false);
        }

        var unrelated = control.Resume(other, "different");
        var resumed = control.Resume(source, "awg");
        var duplicate = control.Resume(source, "different");
        var expected = disconnect ? null : "awg";
        Assert.False(unrelated);
        Assert.NotEqual(disconnect, resumed);
        Assert.False(duplicate);
        Assert.Equal(expected, control.RunningTarget);
    }

    [Fact]
    public void LateConnectionReportCannotRestoreAWithdrawnTunnel()
    {
        var control = new AgentControl();
        control.SetTarget("awg");
        control.SetRunning(true);
        control.SetConnected(true, "awg");
        control.SetTarget("work");
        control.Withdraw("awg", "xray", true);
        control.SetConnected(true, "awg");

        Assert.False(control.Connected);
        Assert.Equal("work", control.Target);
        Assert.Equal("xray", control.RunningTarget);
        control.SetConnected(true, "xray");
        Assert.True(control.Connected);
        var withdrawn = control.Withdrawing("awg");
        Assert.False(withdrawn);
    }
}
