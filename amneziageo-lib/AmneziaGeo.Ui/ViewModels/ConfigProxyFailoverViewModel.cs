using System.Collections.ObjectModel;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed partial class ConfigTransportViewModel
{
    [ObservableProperty]
    private bool _showProxyFailover;

    [ObservableProperty]
    private bool _automaticProxy;

    [ObservableProperty]
    private bool _automaticProxyEnabled;

    [ObservableProperty]
    private TransportProxyChoice? _failoverAddChoice;

    public bool CanEditProxyFailover => ConfigName.Length > 0;
    public ObservableCollection<ProxyFailoverRow> ProxyFailoverRows { get; } = [];
    public ObservableCollection<TransportProxyChoice> FailoverChoices { get; } = [];

    private bool CanEnableAllFailoverProxies() => ProxyFailoverRows.Count > 0;

    [RelayCommand(CanExecute = nameof(CanEnableAllFailoverProxies))]
    private void EnableAllFailoverProxies()
    {
        var eligible = ProxyChoices.Where(choice => choice.IsSelectable).Select(choice => choice.Reference).ToHashSet();
        foreach (var row in ProxyFailoverRows.Where(row => eligible.Contains(row.Reference)))
        {
            row.Enabled = true;
        }
    }

    [RelayCommand]
    private async Task OpenProxyFailoverAsync()
    {
        if (ShowProxyFailover)
        {
            ShowProxyFailover = false;
            return;
        }

        if (CanEditProxyFailover && await ReadProxyFailoverAsync(loadCatalog: true) is { } plan)
        {
            LoadProxyFailover(plan);
            ShowProxyFailover = true;
        }
    }

    [RelayCommand]
    private async Task ApplyProxyFailoverAsync()
    {
        var plan = new ProxyFailoverPlan(AutomaticProxy, AutomaticProxyEnabled,
            [.. ProxyFailoverRows.Select(row => row.Reference)],
            [.. ProxyFailoverRows.Where(row => !row.Enabled).Select(row => row.Reference)],
            [.. ProxyFailoverRows.Where(row => row.Manual).Select(row => row.Reference)]);
        if (await ReadProxyFailoverAsync(plan) is { } saved)
        {
            LoadProxyFailover(saved);
            ShowProxyFailover = false;
        }
    }

    [RelayCommand]
    private void AddFailoverProxy()
    {
        if (FailoverAddChoice is not { Reference: { } reference } choice)
        {
            return;
        }

        ProxyFailoverRows.Add(FailoverRow(reference, choice.Label, enabled: true, manual: true));
        EnableAllFailoverProxiesCommand.NotifyCanExecuteChanged();
        FailoverChoices.Remove(choice);
        FailoverAddChoice = null;
        AutomaticProxy = true;
        AutomaticProxyEnabled = true;
    }

    private async Task<ProxyFailoverPlan?> ReadProxyFailoverAsync(ProxyFailoverPlan? plan = null, bool loadCatalog = false)
    {
        try
        {
            var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpProxyFailover,
                plan is null ? [ConfigName] : [ConfigName, JsonSerializer.Serialize(plan, IpcJson.Options)]));
            if (!ack.Ok)
            {
                StatusMessage = TransportProxyWords.Fault(ack.Message);
                return null;
            }

            if (loadCatalog)
            {
                var catalog = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpListTransportProxies, []));
                if (TransportProxyWords.Read<List<TransportProxySummary>>(catalog) is { } summaries)
                {
                    RefreshProxyCatalog(summaries);
                }
                else
                {
                    StatusMessage = TransportProxyWords.Fault(catalog.Message);
                }
            }

            return JsonSerializer.Deserialize<ProxyFailoverPlan>(ack.Message, IpcJson.Options);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("{0}", ex);
            StatusMessage = Loc.Instance.Get("Proxies_RequestFailed");
            return null;
        }
    }

    private void LoadProxyFailover(ProxyFailoverPlan plan)
    {
        _savedProxyAutomatic = plan.Automatic;
        _savedAutomaticEnabled = plan.Enabled;
        RefreshProxyDetails();
        AutomaticProxy = plan.Automatic;
        AutomaticProxyEnabled = plan.Enabled;
        ProxyFailoverRows.Clear();
        FailoverChoices.Clear();
        FailoverAddChoice = null;

        foreach (var reference in plan.Order)
        {
            var label = ProxyChoices.FirstOrDefault(one => one.Reference == reference)?.Label
                ?? $"{Loc.Instance.Get("Proxies_Missing")} · {reference.Id} · {reference.Source}";
            ProxyFailoverRows.Add(FailoverRow(reference, label, !plan.Disabled.Contains(reference), plan.Manual.Contains(reference)));
        }
        EnableAllFailoverProxiesCommand.NotifyCanExecuteChanged();

        foreach (var choice in ProxyChoices.Where(choice => choice.Reference is not null && choice.IsSelectable
                     && !plan.Order.Contains(choice.Reference)))
        {
            FailoverChoices.Add(choice);
        }
    }

    private ProxyFailoverRow FailoverRow(ProxyReference reference, string label, bool enabled, bool manual) =>
        new(reference, label, enabled, manual, MoveFailoverProxy, RemoveFailoverProxy);

    private void MoveFailoverProxy(ProxyFailoverRow row, int offset)
    {
        var at = ProxyFailoverRows.IndexOf(row);
        var to = at + offset;
        if (at >= 0 && to >= 0 && to < ProxyFailoverRows.Count)
        {
            ProxyFailoverRows.Move(at, to);
        }
    }

    private void RemoveFailoverProxy(ProxyFailoverRow row)
    {
        if (!row.Manual || !ProxyFailoverRows.Remove(row))
        {
            return;
        }

        EnableAllFailoverProxiesCommand.NotifyCanExecuteChanged();
        if (ProxyChoices.FirstOrDefault(choice => choice.Reference == row.Reference && choice.IsSelectable) is { } choice)
        {
            FailoverChoices.Add(choice);
        }
    }
}

internal sealed partial class ProxyFailoverRow : ObservableObject
{
    private readonly Action<ProxyFailoverRow, int> _move;
    private readonly Action<ProxyFailoverRow> _remove;

    [ObservableProperty]
    private bool _enabled;

    public ProxyReference Reference { get; }
    public string Label { get; }
    public bool Manual { get; }

    /// <summary>
    /// ctor
    /// </summary>
    public ProxyFailoverRow(ProxyReference reference, string label, bool enabled, bool manual,
        Action<ProxyFailoverRow, int> move, Action<ProxyFailoverRow> remove)
    {
        Reference = reference;
        Label = label;
        _enabled = enabled;
        Manual = manual;
        _move = move;
        _remove = remove;
    }

    [RelayCommand]
    private void MoveUp() => _move(this, -1);

    [RelayCommand]
    private void MoveDown() => _move(this, 1);

    [RelayCommand]
    private void Remove() => _remove(this);
}
