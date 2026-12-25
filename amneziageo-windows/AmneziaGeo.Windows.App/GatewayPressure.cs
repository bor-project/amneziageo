using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Tracks sustained gateway load and failures to start.
/// </summary>
internal sealed class GatewayPressure
{
    internal const int UdpSendDenied = (int)System.Net.Sockets.SocketError.AccessDenied;
    private const int MinimumFlows = 1024;
    private const int MinimumCorePercent = 75;
    private const int HotIntervals = 3;
    private const int RecoveryIntervals = 2;
    private const int MaximumIntervalMs = 15_000;

    private readonly ILogger _logger;
    private readonly Action<ProtectionIssue, int>? _report;
    private ProtectionIssue _issue;
    private int _code;
    private long _lastSample;
    private double _lastProcessorMs;
    private int _hot;
    private int _cool;

    internal ProtectionIssue Issue => _issue;

    /// <summary>
    /// ctor
    /// </summary>
    public GatewayPressure(ILogger logger, Action<ProtectionIssue, int>? report)
    {
        _logger = logger;
        _report = report;
    }

    public void Started(long now, double processorMilliseconds = 0)
    {
        _lastSample = now;
        _lastProcessorMs = processorMilliseconds;
        _hot = 0;
        _cool = 0;
    }

    public void Failed(Exception ex)
    {
        var issue = WindowsProtection.Classify(ex, gateway: true);
        var code = WindowsProtection.Code(ex);
        Change(issue, code);
    }

    public void Missing()
    {
        Change(ProtectionIssue.None, 2);
    }

    public void Sample(
        long now,
        double processorMs,
        int udpFlows,
        bool sendDenied = false,
        bool recurringReturns = false)
    {
        var elapsed = now - _lastSample;
        var spent = processorMs - _lastProcessorMs;
        _lastSample = now;
        _lastProcessorMs = processorMs;
        if (elapsed is <= 0 or > MaximumIntervalMs || spent < 0)
        {
            _hot = 0;
            _cool = 0;
            return;
        }

        var corePercent = 100 * spent / elapsed;
        var busy = corePercent >= MinimumCorePercent && udpFlows >= MinimumFlows;
        _hot = busy ? _hot + 1 : 0;
        _cool = busy ? 0 : _cool + 1;
        if (recurringReturns)
        {
            Change(ProtectionIssue.GatewayLoop);
        }
        else if (_hot >= HotIntervals && _issue != ProtectionIssue.GatewayOverload)
        {
            _logger.LogError("Tunnel service reached {CorePercent:F0}% of one logical CPU with {UdpFlows} gateway UDP flows across all associations", corePercent, udpFlows);
            Change(ProtectionIssue.GatewayOverload);
        }
        else if (_issue != ProtectionIssue.GatewayOverload || _cool >= RecoveryIntervals)
        {
            if (sendDenied)
            {
                Change(ProtectionIssue.InterferenceSuspected, UdpSendDenied);
            }
            else
            {
                Change(ProtectionIssue.None);
            }
        }
    }

    public void Stopped()
    {
        Change(ProtectionIssue.None);
    }

    private void Change(ProtectionIssue issue, int code = 0)
    {
        if (_issue == issue && _code == code)
        {
            return;
        }

        _issue = issue;
        _code = code;
        _report?.Invoke(issue, code);
    }
}
