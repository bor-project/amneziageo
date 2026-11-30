using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed partial class ConfigTransportViewModel
{
    private sealed record ProxyCheck(ProxyReference Reference, string Definition, string Config, string Target);

    private ProxyCheck? _selectedProxyCheck;
    private bool _selectedProxyVerified;
    private bool _checkSelectedProxy;
    private CancellationTokenSource? _selectedProxyCancellation;

    public bool CanCheckProxyDestination => ProxyDestination is { Port: >= 1 and <= 65535 }
        && (ConfigName.Length > 0 || _draftProxyServerKey.Length > 0);

    public bool ShowSelectedProxy => _selectedProxyVerified && SelectedSummary is { } summary
        && _selectedProxyCheck == CheckKey(summary) && ProxyCompatible(summary);

    public void StartSelectedProxyChecks()
    {
        _checkSelectedProxy = true;
        RefreshProxyDetails();
    }

    public void StopSelectedProxyChecks()
    {
        _checkSelectedProxy = false;
        _selectedProxyCancellation?.Cancel();
        _selectedProxyCancellation = null;
        _selectedProxyCheck = null;
        _selectedProxyVerified = false;
    }

    private ProxyCheck CheckKey(TransportProxySummary summary) =>
        new(summary.Reference, TransportProxyWords.Definition(summary), ConfigName, ProxyTargetIdentity);

    private void UpdateSelectedProxyCheck()
    {
        if (!_checkSelectedProxy)
        {
            return;
        }

        var summary = SelectedSummary;
        var target = ProxyDestination;
        var key = summary is not null && ProxyCompatible(summary) && target is not null ? CheckKey(summary) : null;
        if (key == _selectedProxyCheck)
        {
            return;
        }

        _selectedProxyCancellation?.Cancel();
        _selectedProxyCancellation = null;
        _selectedProxyCheck = key;
        _selectedProxyVerified = false;
        if (key is not null && summary is not null && target is not null)
        {
            _ = CheckSelectedProxyAsync(summary, target);
        }
    }

    private async Task CheckSelectedProxyAsync(TransportProxySummary summary, ProxyDestination target)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _selectedProxyCancellation = cancellation;
        try
        {
            var result = await CheckProxyAsync(summary, target, cancellation.Token);
            if (ReferenceEquals(_selectedProxyCancellation, cancellation))
            {
                _selectedProxyCancellation = null;
                ApplySelectedProxyCheck(summary, result);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (ReferenceEquals(_selectedProxyCancellation, cancellation))
            {
                _selectedProxyCancellation = null;
                LogProxyCheckFailure(summary.Reference, new(TransportProxyAvailability.Unavailable, "proxy-no-answer",
                    Diagnostic: new("connect", "timeout")));
            }
        }
    }

    public void ApplySelectedProxyCheck(TransportProxySummary summary, TransportProxyProbeResult result)
    {
        if (SelectedSummary is not { } selected || CheckKey(selected) != CheckKey(summary))
        {
            return;
        }

        _selectedProxyCancellation?.Cancel();
        _selectedProxyCancellation = null;
        _selectedProxyCheck = CheckKey(summary);
        _selectedProxyVerified = TransportProxyWords.Verified(result);
        RefreshProxyDetails();
    }

    public async Task<TransportProxyProbeResult> CheckProxyAsync(TransportProxySummary summary, ProxyDestination target, CancellationToken ct)
    {
        try
        {
            var args = new List<string>
            {
                JsonSerializer.Serialize(summary.Reference, IpcJson.Options), ConfigName, target.Host, target.Port.ToString(CultureInfo.InvariantCulture),
            };
            if (ConfigName.Length == 0)
            {
                args.Add(_draftProxyServerKey);
            }

            var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpProbeTransportProxy, args)).WaitAsync(ct).ConfigureAwait(false);
            var result = TransportProxyWords.Read<TransportProxyProbeResult>(ack)
                ?? new(TransportProxyAvailability.Unavailable, ack.Ok ? "proxy-bad-answer" : ack.Message);
            LogProxyCheckFailure(summary.Reference, result);
            return result;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            Trace.TraceError("{0}", ex);
            var result = new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, "proxy-no-answer");
            LogProxyCheckFailure(summary.Reference, result);
            return result;
        }
    }

    public void LogProxyCheckFailure(ProxyReference? reference, TransportProxyProbeResult result)
    {
        if (!TransportProxyWords.Verified(result))
        {
            var id = reference?.Id ?? "draft";
            _ = WriteProxyLogAsync($"Proxy configuration check ({id}): {TransportProxyWords.Fault(result.Fault, result.Diagnostic)}");
        }
    }

    public void LogProxyRefreshFailure(string config, string code) =>
        _ = WriteProxyLogAsync($"Proxy catalog refresh ({config}): {TransportProxyWords.Fault(code)}");

    private async Task WriteProxyLogAsync(string message)
    {
        try
        {
            await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpLogClient, [message])).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceError("{0}", ex);
        }
    }
}
