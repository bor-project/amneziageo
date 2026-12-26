using System.ComponentModel;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class WindowsProtectionTests
{
    private const string Target = "one";
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(225, ProtectionIssue.LaunchDenied)]
    [InlineData(226, ProtectionIssue.LaunchDenied)]
    [InlineData(1260, ProtectionIssue.LaunchDenied)]
    [InlineData(5, ProtectionIssue.InterferenceSuspected)]
    [InlineData(10013, ProtectionIssue.InterferenceSuspected)]
    [InlineData(10048, ProtectionIssue.None)]
    [InlineData(10060, ProtectionIssue.None)]
    [InlineData(10061, ProtectionIssue.None)]
    [InlineData(1053, ProtectionIssue.None)]
    public void SeparatesDefiniteDenialsFromAmbiguousAndUnrelatedErrors(int code, ProtectionIssue expected)
    {
        var native = new Win32Exception(code);
        var failure = new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "private detail", native);
        var issue = WindowsProtection.Classify(failure);
        Assert.Equal(expected, issue);
    }

    [Fact]
    public void WebSocketFailureCrossesTheServiceBoundaryWithoutRawErrorText()
    {
        var check = new WindowsProtection { Carrier = ProtectedComponent.WebSocket, StartingCarrier = true };
        check.WebSocket(ProtectionIssue.LaunchDenied, 225);
        var error = new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "private detail");
        var signal = check.StartupFailure(error, Start);
        var json = JsonSerializer.Serialize(signal);
        Assert.DoesNotContain("private detail", json);
        var read = ProtectionSignal.Read(json, Start, NullLogger.Instance);
        Assert.NotNull(read);
        Assert.Equal(ProtectedComponent.WebSocket, read.Component);
        Assert.Equal(225, read.Code);
        var unknown = WindowsProtection.Resolve(Target, read, null);
        Assert.NotNull(unknown);
        Assert.Null(unknown.Product);
        Assert.Equal(ProtectionIssue.LaunchDenied, unknown.Issue);
        var next = Start.AddMilliseconds(1);
        var stale = ProtectionSignal.Read(json, next, NullLogger.Instance);
        Assert.Null(stale);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("broken")]
    [InlineData("{}")]
    [InlineData("""{"Issue":200,"SinceUtc":"2026-01-01T12:00:00Z"}""")]
    [InlineData("""{"Component":200,"SinceUtc":"2026-01-01T12:00:00Z"}""")]
    [InlineData("""{"Issue":1,"SinceUtc":"2999-01-01T12:00:00Z"}""")]
    public void IgnoresIncompleteAndInvalidStoredSignals(string? value)
    {
        var signal = ProtectionSignal.Read(value, Start, NullLogger.Instance);
        Assert.Null(signal);
    }

    [Fact]
    public void WebSocketTimeoutNeedsARecordedNetworkBlockToShowAProtectionWarning()
    {
        var check = new WindowsProtection { Carrier = ProtectedComponent.WebSocket, StartingCarrier = true };
        var error = new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "failed to listen");
        var signal = check.StartupFailure(error, Start);
        Assert.NotNull(signal);
        var ordinary = WindowsProtection.Resolve(Target, signal, null);
        Assert.Null(ordinary);
        var matched = WindowsProtection.Resolve(Target, signal, "Kaspersky");
        Assert.NotNull(matched);
        Assert.Equal(ProtectionIssue.NetworkDenied, matched.Issue);
        Assert.Equal("Kaspersky", matched.Product);
    }

    [Fact]
    public void WebSocketPreflightDenialPreservesTheCodeAndNetworkOperation()
    {
        var check = new WindowsProtection { Carrier = ProtectedComponent.WebSocket, StartingCarrier = true };
        var detail = new TransportProxyDiagnostic("connect", "access-denied");
        var fault = new TransportProxyFault("proxy-no-answer", detail);
        var error = new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, fault.Message, fault);
        var signal = check.StartupFailure(error, Start);
        Assert.NotNull(signal);
        Assert.Equal((int)SocketError.AccessDenied, signal.Code);
        Assert.Equal(ProtectionIssue.NetworkDenied, WindowsProtection.Operation(signal));
        var ambiguous = WindowsProtection.Resolve(Target, signal, null);
        Assert.Equal(ProtectionIssue.InterferenceSuspected, ambiguous?.Issue);
        Assert.Null(ambiguous?.Product);
    }

    [Fact]
    public void MissingGatewayWithoutAnEventDoesNotBlameProtection()
    {
        var check = new WindowsProtection();
        var pressure = new GatewayPressure(NullLogger.Instance, check.Gateway);
        pressure.Missing();
        var missing = check.Current;
        Assert.True(missing.Pending);
        var absent = WindowsProtection.Resolve(Target, missing, null);
        Assert.Null(absent);
        var confirmed = WindowsProtection.Resolve(Target, missing, "Microsoft Defender");
        Assert.Equal(ProtectionIssue.GatewayDenied, confirmed?.Issue);
        pressure.Started(0);
        pressure.Sample(5000, 100, 0);
        Assert.False(check.Current.Pending);
    }

    [Fact]
    public void TimeoutIsNotADenialAndAccessDeniedDoesNotIdentifyAProduct()
    {
        var check = new WindowsProtection();
        var timeout = new TimeoutException();
        var failed = check.StartupFailure(timeout, Start);
        Assert.Null(failed);
        var denied = new SocketException(10013);
        var signal = check.StartupFailure(denied, Start);
        Assert.NotNull(signal);
        var ambiguous = WindowsProtection.Resolve(Target, signal, null);
        Assert.Equal(ProtectionIssue.InterferenceSuspected, ambiguous?.Issue);
        Assert.Null(ambiguous?.Product);
        var confirmed = WindowsProtection.Resolve(Target, signal, "Microsoft Defender");
        Assert.Equal(ProtectionIssue.NetworkDenied, confirmed?.Issue);
        Assert.Equal("Microsoft Defender", confirmed?.Product);
    }

    [Fact]
    public void ARecoveredTransportRevealsAnyRemainingGatewayWarning()
    {
        var check = new WindowsProtection();
        check.Gateway(ProtectionIssue.GatewayOverload, 0);
        var busy = check.Current;
        var load = WindowsProtection.Resolve(Target, busy, "Kaspersky");
        Assert.Null(load?.Product);
        Assert.Equal(ProtectionIssue.GatewayOverload, load?.Issue);
        check.WebSocketAccessChanged(SocketError.AccessDenied);
        Assert.Equal(ProtectedComponent.WebSocket, check.Current.Component);
        Assert.Equal(ProtectionIssue.InterferenceSuspected, check.Current.Issue);
        check.WebSocketAccessChanged(SocketError.Success);
        Assert.Same(busy, check.Current);
        check.Gateway(ProtectionIssue.None, 0);
        Assert.False(check.Current.Pending);
    }

    [WindowsFact("The Windows service and agent communicate over a local named pipe")]
    public async Task RuntimePipeReportsAWarningAndItsRecovery()
    {
        var tunnel = $"check-{Guid.NewGuid():N}";
        using var session = new CancellationTokenSource(10000);
        var token = session.Token;
        var check = new WindowsProtection();
        check.Gateway(ProtectionIssue.GatewayDenied, 225);
        var server = RuntimeSnapshotPipe.ServeAsync(tunnel, Serve, NullLogger.Instance, token);
        try
        {
            var denied = await RuntimeSnapshotPipe.ReadProtectionAsync(tunnel, NullLogger.Instance, token).ConfigureAwait(false);
            Assert.Equal(check.Current, denied);
            check.Gateway(ProtectionIssue.None, 0);
            var recovered = await RuntimeSnapshotPipe.ReadProtectionAsync(tunnel, NullLogger.Instance, token).ConfigureAwait(false);
            Assert.Equal(ProtectionSignal.Clear, recovered);
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            await server.ConfigureAwait(false);
        }

        Task<string> Serve(string operation, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var value = operation == RuntimeSnapshotPipe.OpProtection ? JsonSerializer.Serialize(check.Current) : "null";
            return Task.FromResult(value);
        }
    }

    [WindowsFact("The Windows service and agent communicate over a local named pipe")]
    public async Task ProtectionStreamPublishesChangesAndDiscardsWorkFromAClosedSession()
    {
        var tunnel = $"check-{Guid.NewGuid():N}";
        using var lifetime = new CancellationTokenSource(15000);
        var token = lifetime.Token;
        using var oldSession = CancellationTokenSource.CreateLinkedTokenSource(token);
        var states = Channel.CreateUnbounded<ProtectionSignal>();
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discarded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new WindowsProtection();
        first.Gateway(ProtectionIssue.GatewayOverload, 0);
        var serving = ProtectionPipe.ServeAsync(tunnel, first, NullLogger.Instance, oldSession.Token);
        var watching = ProtectionPipe.WatchAsync(tunnel, ReceiveAsync, NullLogger.Instance, token);
        var replacement = Task.CompletedTask;
        try
        {
            await ExpectAsync(first.Current).ConfigureAwait(false);
            first.Gateway(ProtectionIssue.GatewayOverload, 0);
            first.WebSocket(ProtectionIssue.LaunchDenied, 225);
            await ExpectAsync(first.Current).ConfigureAwait(false);
            first.WebSocket(ProtectionIssue.None, 0);
            await ExpectAsync(first.Current).ConfigureAwait(false);
            first.Gateway(ProtectionIssue.None, 0);
            await ExpectAsync(ProtectionSignal.Clear).ConfigureAwait(false);

            first.Gateway(ProtectionIssue.GatewayLoop, 0);
            await checking.Task.WaitAsync(token).ConfigureAwait(false);
            await oldSession.CancelAsync().ConfigureAwait(false);
            await serving.ConfigureAwait(false);
            await discarded.Task.WaitAsync(token).ConfigureAwait(false);

            var next = new WindowsProtection();
            next.Gateway(ProtectionIssue.GatewayDenied, 226);
            replacement = ProtectionPipe.ServeAsync(tunnel, next, NullLogger.Instance, token);
            await ExpectAsync(next.Current).ConfigureAwait(false);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await serving.ConfigureAwait(false);
            await replacement.ConfigureAwait(false);
            try
            {
                await watching.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        async Task ReceiveAsync(ProtectionSignal signal, CancellationToken source)
        {
            if (signal.Issue == ProtectionIssue.GatewayLoop)
            {
                checking.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, source).ConfigureAwait(false);
                }
                finally
                {
                    discarded.TrySetResult();
                }
            }

            await states.Writer.WriteAsync(signal, source).ConfigureAwait(false);
        }

        async Task ExpectAsync(ProtectionSignal expected)
        {
            var received = await states.Reader.ReadAsync(token).ConfigureAwait(false);
            Assert.Equal(expected, received);
        }
    }

    [WindowsFact("A previously started tunnel may only serve the legacy snapshot")]
    public async Task ProtectionStreamReadsLegacySnapshotWhileWaitingForNotifications()
    {
        var tunnel = $"check-{Guid.NewGuid():N}";
        using var lifetime = new CancellationTokenSource(15000);
        var ct = lifetime.Token;
        var states = Channel.CreateUnbounded<ProtectionSignal>();
        var legacy = new WindowsProtection();
        legacy.Gateway(ProtectionIssue.GatewayOverload, 0);
        var response = JsonSerializer.Serialize(legacy.Current);
        var serving = RuntimeSnapshotPipe.ServeAsync(tunnel, (_, _) => Task.FromResult(response), NullLogger.Instance, ct);
        var next = Task.CompletedTask;
        var watching = ProtectionPipe.WatchAsync(tunnel, ReceiveAsync, NullLogger.Instance, ct);
        try
        {
            var snapshot = await states.Reader.ReadAsync(ct).ConfigureAwait(false);
            Assert.Equal(legacy.Current, snapshot);

            var updated = new WindowsProtection();
            next = ProtectionPipe.ServeAsync(tunnel, updated, NullLogger.Instance, ct);
            snapshot = await states.Reader.ReadAsync(ct).ConfigureAwait(false);
            Assert.Equal(ProtectionSignal.Clear, snapshot);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await serving.ConfigureAwait(false);
            await next.ConfigureAwait(false);
            try
            {
                await watching.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }

        Task ReceiveAsync(ProtectionSignal signal, CancellationToken source)
        {
            return states.Writer.WriteAsync(signal, source).AsTask();
        }
    }

    [Fact]
    public void WarningsBelongToOneRunningProfileAndDoNotSurviveACancelOrRestart()
    {
        var control = new AgentControl();
        control.SetTarget(Target);
        control.SetRunning(true);
        var warning = new ProtectionWarning(Target, ProtectionIssue.GatewayDenied, "Kaspersky");
        var first = control.SetProtection(Target, warning, CancellationToken.None);
        var duplicate = control.SetProtection(Target, warning, CancellationToken.None);
        Assert.True(first);
        Assert.False(duplicate);
        var other = control.ProtectionFor("two");
        Assert.Null(other);
        control.FailConnect(ConnectFailureReason.UnderlayUnreachable, null);
        var failed = control.ProtectionFor(Target);
        Assert.Same(warning, failed);
        control.SetRunning(true);
        var fresh = control.ProtectionFor(Target);
        Assert.Null(fresh);
        var token = new CancellationToken(true);
        var cancelled = control.SetProtection(Target, warning, token);
        Assert.False(cancelled);
        control.SetProtection(Target, warning, CancellationToken.None);
        control.SetRunning(false);
        var stopped = control.ProtectionFor(Target);
        Assert.Null(stopped);
        control.SetTarget("two");
        control.SetRunning(true);
        var stale = control.SetProtection(Target, warning, CancellationToken.None);
        Assert.False(stale);
    }
}
