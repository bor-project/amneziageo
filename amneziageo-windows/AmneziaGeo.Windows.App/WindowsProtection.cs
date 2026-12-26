using System.ComponentModel;
using System.Net.Sockets;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal enum ProtectedComponent
{
    Tunnel,
    Gateway,
    WebSocket,
    HttpProxy
}

internal sealed record ProtectionSignal(
    ProtectedComponent Component,
    ProtectionIssue Issue,
    int Code,
    DateTime SinceUtc,
    bool CheckLaunch = false,
    bool CheckNetwork = false)
{
    internal static readonly ProtectionSignal Clear = new(ProtectedComponent.Tunnel, ProtectionIssue.None, 0, DateTime.MinValue);

    internal bool Pending => Issue != ProtectionIssue.None || CheckLaunch || CheckNetwork;

    internal static ProtectionSignal? Read(string? value, DateTime attempt, ILogger logger)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            var signal = JsonSerializer.Deserialize<ProtectionSignal>(value);
            if (signal is null || signal.SinceUtc < attempt || signal.SinceUtc > DateTime.UtcNow
                || !Enum.IsDefined(signal.Component) || !Enum.IsDefined(signal.Issue))
            {
                return null;
            }

            return signal;
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Invalid component failure record");
            return null;
        }
    }
}

internal sealed record ProtectionWarning(string Target, ProtectionIssue Issue, string? Product);

/// <summary>
/// Tracks access failures and sustained gateway pressure for one tunnel.
/// </summary>
internal sealed class WindowsProtection
{
    private readonly Lock _stateGate = new();
    private ProtectionSignal _gateway = ProtectionSignal.Clear;
    private ProtectionSignal _transport = ProtectionSignal.Clear;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal ProtectedComponent Carrier { get; set; }
    internal bool StartingCarrier { get; set; }
    private ProtectionSignal Effective => _transport.Pending ? _transport : _gateway;

    internal ProtectionSignal Current
    {
        get
        {
            lock (_stateGate)
            {
                return Effective;
            }
        }
    }

    internal (ProtectionSignal Signal, Task Changed) Snapshot()
    {
        lock (_stateGate)
        {
            return (Effective, _changed.Task);
        }
    }

    internal void Gateway(ProtectionIssue issue, int code)
    {
        var component = code == GatewayPressure.UdpSendDenied ? ProtectedComponent.Tunnel : ProtectedComponent.Gateway;
        SetSignal(ref _gateway, component, issue, code);
    }

    internal void WebSocket(ProtectionIssue issue, int code)
    {
        SetSignal(ref _transport, ProtectedComponent.WebSocket, issue, code);
    }

    internal void WebSocketAccessChanged(SocketError code)
    {
        var issue = code == SocketError.AccessDenied ? ProtectionIssue.InterferenceSuspected : ProtectionIssue.None;
        WebSocket(issue, (int)code);
    }

    private void SetSignal(
        ref ProtectionSignal source,
        ProtectedComponent component,
        ProtectionIssue issue,
        int code)
    {
        lock (_stateGate)
        {
            var previous = Effective;
            source = Record(source, component, issue, code);
            if (Effective != previous)
            {
                var changed = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                changed.TrySetResult();
            }
        }
    }

    private static ProtectionSignal Record(
        ProtectionSignal previous,
        ProtectedComponent component,
        ProtectionIssue issue,
        int code)
    {
        var missing = component == ProtectedComponent.Gateway && code == 2;
        if (issue == ProtectionIssue.None && !missing)
        {
            return ProtectionSignal.Clear;
        }

        if (previous.Component == component && previous.Issue == issue && previous.Code == code)
        {
            return previous;
        }

        var lookback = code == GatewayPressure.UdpSendDenied ? -5 : -2;
        var since = DateTime.UtcNow.AddSeconds(lookback);
        return new ProtectionSignal(component, issue, code, since, missing);
    }

    internal ProtectionSignal? StartupFailure(Exception error, DateTime started)
    {
        lock (_stateGate)
        {
            if (_transport is { Issue: not ProtectionIssue.None } failure)
            {
                return failure with { SinceUtc = started };
            }
        }

        var code = Code(error);
        var issue = Classify(error);
        if (error is ConnectFailureException { Reason: ConnectFailureReason.LoopbackBlocked })
        {
            issue = ProtectionIssue.InterferenceSuspected;
        }

        if (issue == ProtectionIssue.None && !StartingCarrier)
        {
            return null;
        }

        var component = StartingCarrier ? Carrier : ProtectedComponent.Tunnel;
        var webSocket = component == ProtectedComponent.WebSocket;
        var checkNetwork = webSocket && error is ConnectFailureException { Reason: ConnectFailureReason.UnderlayUnreachable };
        if (webSocket && issue == ProtectionIssue.None && !checkNetwork)
        {
            return null;
        }

        return new ProtectionSignal(component, issue, code, started, CheckLaunch: StartingCarrier && !webSocket,
            CheckNetwork: checkNetwork);
    }

    internal static int Code(Exception error)
    {
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is TransportProxyFault { Diagnostic: { Stage: "connect", Reason: "access-denied" } })
            {
                return (int)SocketError.AccessDenied;
            }

            if (cause is Win32Exception native)
            {
                return native.NativeErrorCode;
            }

            if (cause is UnauthorizedAccessException)
            {
                return 5;
            }
        }

        return 0;
    }

    internal static ProtectionIssue Classify(Exception error, bool gateway = false)
    {
        var code = Code(error);
        return Classify(code, gateway);
    }

    internal static ProtectionIssue Classify(int code, bool gateway = false)
    {
        return code switch
        {
            225 or 226 or 1260 => gateway ? ProtectionIssue.GatewayDenied : ProtectionIssue.LaunchDenied,
            5 or (int)SocketError.AccessDenied => ProtectionIssue.InterferenceSuspected,
            _ => ProtectionIssue.None
        };
    }

    internal static string Executable(ProtectedComponent component)
    {
        if (component is ProtectedComponent.Tunnel or ProtectedComponent.WebSocket or ProtectedComponent.HttpProxy)
        {
            return ServiceManager.ServiceHost();
        }

        if (component != ProtectedComponent.Gateway)
        {
            throw new ArgumentOutOfRangeException(nameof(component));
        }

        return Path.Combine(AppContext.BaseDirectory, GatewayAdapter.Library);
    }

    internal static ProtectionIssue Operation(ProtectionSignal signal)
    {
        if (signal.Issue is ProtectionIssue.GatewayOverload or ProtectionIssue.GatewayLoop)
        {
            return signal.Issue;
        }

        if (signal.CheckNetwork)
        {
            return ProtectionIssue.NetworkDenied;
        }

        return signal.CheckLaunch || signal.Component == ProtectedComponent.Gateway
            || signal.Issue == ProtectionIssue.LaunchDenied || signal.Code == 5
            ? ProtectionIssue.LaunchDenied : ProtectionIssue.NetworkDenied;
    }

    internal static ProtectionWarning? Resolve(
        string target,
        ProtectionSignal signal,
        string? product)
    {
        var issue = signal.Issue;
        if (issue is ProtectionIssue.GatewayOverload or ProtectionIssue.GatewayLoop)
        {
            product = null;
        }
        else if (product is not null)
        {
            issue = signal.Component == ProtectedComponent.Gateway ? ProtectionIssue.GatewayDenied : Operation(signal);
        }

        return issue == ProtectionIssue.None ? null : new ProtectionWarning(target, issue, product);
    }
}
