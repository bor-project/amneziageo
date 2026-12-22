using System.ComponentModel;
using System.Net.Sockets;
using System.Text.Json;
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
    public void MissingCarrierNeedsARecordedBlockToShowAnyProtectionWarning()
    {
        var check = new WindowsProtection { Carrier = ProtectedComponent.WebSocket, StartingCarrier = true };
        var error = new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "failed to listen");
        var signal = check.StartupFailure(error, Start);
        Assert.NotNull(signal);
        var ordinary = WindowsProtection.Resolve(Target, signal, null);
        Assert.Null(ordinary);
        var matched = WindowsProtection.Resolve(Target, signal, "Kaspersky");
        Assert.NotNull(matched);
        Assert.Equal(ProtectionIssue.LaunchDenied, matched.Issue);
        Assert.Equal("Kaspersky", matched.Product);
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
        check.WebSocket(ProtectionIssue.LaunchDenied, 226);
        Assert.Equal(ProtectedComponent.WebSocket, check.Current.Component);
        check.WebSocket(ProtectionIssue.None, 0);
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
