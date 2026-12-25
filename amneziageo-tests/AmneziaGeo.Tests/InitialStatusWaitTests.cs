using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class InitialStatusWaitTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TimeoutWaitsForASnapshotRatherThanAPipe(bool pipeConnected)
    {
        var vm = new MainWindowViewModel(new NullAgentConnection(), new UiPreferences());
        var deadline = new Deadline();
        vm.StartInitialStatusWait(deadline.Schedule);
        vm.SetAgentConnected(pipeConnected);
        vm.StartInitialStatusWait(deadline.Schedule);

        Assert.False(vm.InitialStatusTimedOut);
        Assert.Equal(1, deadline.Scheduled);
        deadline.Fire();
        Assert.True(vm.InitialStatusTimedOut);
        Assert.False(vm.Home.IsReady);

        vm.SetAgentConnected(true);
        Assert.True(vm.InitialStatusTimedOut);
        vm.Apply(new StatusSnapshot("test", null, []));
        Assert.False(vm.InitialStatusTimedOut);
        Assert.True(vm.Home.IsReady);

        vm.SetAgentConnected(false);
        vm.StartInitialStatusWait(deadline.Schedule);
        Assert.Equal(1, deadline.Scheduled);
    }

    [Fact]
    public void TimelySnapshotCancelsTimeout()
    {
        var vm = new MainWindowViewModel(new NullAgentConnection(), new UiPreferences());
        var deadline = new Deadline();
        vm.StartInitialStatusWait(deadline.Schedule);

        vm.Apply(new StatusSnapshot("test", null, []));
        deadline.Fire();
        Assert.True(vm.Home.IsReady);
        Assert.False(vm.InitialStatusTimedOut);
    }

    [Fact]
    public void ClosedWindowCancelsTimeoutAndReopeningStartsAnother()
    {
        var vm = new MainWindowViewModel(new NullAgentConnection(), new UiPreferences());
        var deadline = new Deadline();
        vm.StartInitialStatusWait(deadline.Schedule);

        vm.StopInitialStatusWait();
        deadline.Fire();
        Assert.False(vm.InitialStatusTimedOut);

        vm.StartInitialStatusWait(deadline.Schedule);
        Assert.Equal(2, deadline.Scheduled);
        deadline.Fire();
        Assert.True(vm.InitialStatusTimedOut);
    }

    private sealed class Deadline : IDisposable
    {
        private Action? _elapsed;
        public int Scheduled { get; private set; }

        public IDisposable Schedule(Action elapsed, TimeSpan delay)
        {
            Assert.Equal(TimeSpan.FromSeconds(MainWindowViewModel.InitialStatusTimeoutSeconds), delay);
            Scheduled++;
            _elapsed = elapsed;
            return this;
        }

        public void Fire() => _elapsed?.Invoke();

        public void Dispose() => _elapsed = null;
    }
}
