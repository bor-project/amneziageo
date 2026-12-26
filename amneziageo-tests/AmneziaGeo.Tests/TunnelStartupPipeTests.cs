using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class TunnelStartupPipeTests
{
    [Fact]
    public async Task CancellationReachesOnlyTheNamedStartup()
    {
        using var stop = new CancellationTokenSource();
        var first = "startup-first-" + Guid.NewGuid().ToString("N");
        var second = "startup-second-" + Guid.NewGuid().ToString("N");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstServer = Serve(first, reached);
        var secondServer = Serve(second, other);
        try
        {
            await RuntimeSnapshotPipe.CancelStartupAsync(first, NullLogger.Instance).ConfigureAwait(false);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            Assert.False(other.Task.IsCompleted);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(firstServer, secondServer).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }

        Task Serve(string name, TaskCompletionSource signal)
        {
            return RuntimeSnapshotPipe.ServeAsync(name, (op, _) =>
            {
                if (op == RuntimeSnapshotPipe.OpCancelStartup)
                {
                    signal.TrySetResult();
                }

                return Task.FromResult("ok");
            }, NullLogger.Instance, stop.Token);
        }
    }

    [WindowsFact("Runtime pipe security")]
    public async Task RuntimePipeBelongsToTheServiceUser()
    {
        using var stop = new CancellationTokenSource();
        var tunnel = $"acl-{Guid.NewGuid():N}";
        var pipeName = RuntimeSnapshotPipe.Name(tunnel);
        var server = RuntimeSnapshotPipe.ServeAsync(tunnel, (_, _) => Task.FromResult(string.Empty), NullLogger.Instance, stop.Token);
        try
        {
            using var client = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await client.ConnectAsync(2000, stop.Token).ConfigureAwait(false);
            using var identity = WindowsIdentity.GetCurrent();
            var security = client.GetAccessControl();
            var owner = security.GetOwner(typeof(SecurityIdentifier));
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            var access = Assert.IsType<PipeAccessRule>(Assert.Single(rules));
            Assert.Equal(identity.User, owner);
            Assert.Equal(owner, access.IdentityReference);
            Assert.Equal(AccessControlType.Allow, access.AccessControlType);
            Assert.Equal(PipeAccessRights.FullControl, access.PipeAccessRights);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await server.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task MissingStartupDoesNotBlockTheStopLoop()
    {
        var elapsed = Stopwatch.StartNew();
        await RuntimeSnapshotPipe.CancelStartupAsync("missing-" + Guid.NewGuid().ToString("N"), NullLogger.Instance).ConfigureAwait(false);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2));
    }
}
