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
    private const int EarlyExitLimit = 2;
    private const int MaximumIntervalMs = 15_000;

    private readonly ILogger _logger;
    private readonly Action<ProtectionIssue, int>? _report;
    private ProtectionIssue _issue;
    private int _code;
    private long _lastSample;
    private double _lastProcessorMs;
    private int _hot;
    private int _cool;
    private int _earlyExits;
    private bool _sampled;

    internal ProtectionIssue Issue => _issue;

    /// <summary>
    /// ctor
    /// </summary>
    public GatewayPressure(ILogger logger, Action<ProtectionIssue, int>? report)
    {
        _logger = logger;
        _report = report;
    }

    public void Started(long now)
    {
        _sampled = false;
        _lastSample = now;
        _lastProcessorMs = 0;
        _hot = 0;
        _cool = 0;
    }

    public void Failed(Exception ex)
    {
        _earlyExits = 0;
        var issue = WindowsProtection.Classify(ex, gateway: true);
        var code = WindowsProtection.Code(ex);
        Change(issue, code);
    }

    public void Missing()
    {
        _earlyExits = 0;
        Change(ProtectionIssue.None, 2);
    }

    public void Exited(int exitCode, long now)
    {
        var early = exitCode != 0 && !_sampled && now - _lastSample <= MaximumIntervalMs;
        _earlyExits = early ? _earlyExits + 1 : 0;
        var issue = _earlyExits >= EarlyExitLimit ? ProtectionIssue.InterferenceSuspected : ProtectionIssue.None;
        var code = issue == ProtectionIssue.None ? 0 : exitCode;
        Change(issue, code);
    }

    public void Sample(
        long now,
        double processorMs,
        int udpFlows,
        bool sendDenied = false,
        bool recurringReturns = false)
    {
        _earlyExits = 0;
        _sampled = true;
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
            _logger.LogError("Gateway load reached {CorePercent:F0}% of one logical CPU with {UdpFlows} UDP flows across all associations", corePercent, udpFlows);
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
        _earlyExits = 0;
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
