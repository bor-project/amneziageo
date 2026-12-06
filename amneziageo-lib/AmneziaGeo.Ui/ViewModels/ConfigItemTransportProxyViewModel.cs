using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal partial class ConfigItemViewModel
{
    private ConfigEntry? _proxyEntry;
    private IReadOnlyList<TransportProxySummary> _proxyCatalog = [];
    public string SelectedProxyText => $"{Loc.Instance.Get("Proxies_Selected")}: {TransportProxyPresentation.Selected(_proxyCatalog, SelectedProxyReference)}";
    public bool HasProxySelection => _proxyEntry is { TransportProxyChosen: true } or { TransportProxy: not null };
    public bool HasRunningProxy => _proxyEntry?.Status is ConnectionStatus.Connected or ConnectionStatus.Connecting;
    public bool ProxyEnabled => SelectedProxyReference is not null && (_proxyEntry?.TransportProxyPlan?.Enabled ?? _proxyEntry?.TransportProxyEnabled) == true;
    public bool CanToggleProxy => SelectedProxyReference is { } reference
        && (HasProxyPlan || ProxyEnabled || _proxyCatalog.Any(one => one.Reference == reference && !one.Missing && one.Fault != "proxy-platform-unsupported"
            && one.CompatibleConfigs?.Contains(Name, StringComparer.Ordinal) == true));
    public bool HasProxyPlan => _proxyEntry?.TransportProxyPlan is not null;
    public Func<ConfigItemViewModel, bool, Task<bool>>? SaveProxy { get; set; }
    private IAsyncRelayCommand? _toggleProxy;
    public IAsyncRelayCommand ToggleProxyCommand => _toggleProxy ??= new AsyncRelayCommand(ToggleProxyAsync, () => CanToggleProxy);

    private async Task ToggleProxyAsync()
    {
        if (_proxyEntry is not { } entry || !CanToggleProxy || SaveProxy is not { } save)
        {
            return;
        }

        var enabled = !ProxyEnabled;
        if (HasProxyPlan)
        {
            await save(this, enabled);
            return;
        }

        var pending = entry with { TransportProxyEnabled = enabled };
        _proxyEntry = pending;
        RefreshTransportProxyWords();
        if (!await save(this, enabled) && ReferenceEquals(_proxyEntry, pending))
        {
            _proxyEntry = entry;
            RefreshTransportProxyWords();
        }
    }

    public ProxyReference? SelectedProxyReference => _proxyEntry?.TransportProxyPlan is { } plan
        ? plan.Order.FirstOrDefault(reference => !plan.Disabled.Contains(reference)) : _proxyEntry?.TransportProxy;
    private TransportProxySummary? HomeProxy => TransportProxyPresentation.FindExact(_proxyCatalog, SelectedProxyReference);
    public string HomeProxyLabel => HomeProxy is { Missing: false } summary
        ? TransportProxyWords.Address(summary.Host, summary.Port, summary.Path)
        : Loc.Instance.Get(SelectedProxyReference is null ? "Proxies_None" : "Proxies_Missing");
    public string ActualProxyText => $"{Loc.Instance.Get("Proxies_ActuallyUsed")}: {TransportProxyPresentation.Running(_proxyCatalog, _proxyEntry?.RunningTransport)}";

    public void ApplyTransportProxy(ConfigEntry entry, IReadOnlyList<TransportProxySummary> catalog)
    {
        _proxyEntry = entry;
        _proxyCatalog = catalog;
        RefreshTransportProxyWords();
    }

    public void ApplyProxyUsage(ProxyFailoverPlan plan)
    {
        if (_proxyEntry is { } entry)
        {
            _proxyEntry = entry with { TransportProxyPlan = plan, TransportProxyEnabled = plan.Enabled };
            RefreshTransportProxyWords();
        }
    }

    public void RefreshTransportProxyWords()
    {
        _toggleProxy?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedProxyText));
        OnPropertyChanged(nameof(HomeProxyLabel));
        OnPropertyChanged(nameof(HasProxySelection));
        OnPropertyChanged(nameof(HasRunningProxy));
        OnPropertyChanged(nameof(ActualProxyText));
        OnPropertyChanged(nameof(ProxyEnabled));
        OnPropertyChanged(nameof(CanToggleProxy));
        OnPropertyChanged(nameof(Tags));
    }
}
