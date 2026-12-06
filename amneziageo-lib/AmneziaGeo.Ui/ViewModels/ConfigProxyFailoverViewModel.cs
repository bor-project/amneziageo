using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed partial class ConfigTransportViewModel
{
    private ProxyFailoverPlan? _proxyPlan;
    private Task _proxyPlanSave = Task.CompletedTask;
    private int _proxyPlanEdits;
    private bool _draftProxyPlanChanged;

    public IReadOnlyList<ProxyReference> ProxyListOrder => _proxyPlan?.Order ?? [];
    public IReadOnlyList<ProxyReference> EnabledProxyReferences => _proxyPlan is { } plan
        ? plan.Enabled ? plan.Order.Where(reference => !plan.Disabled.Contains(reference)).ToArray() : []
        : SelectedProxyEnabled && SelectedProxyChoice?.Reference is { } reference ? [reference] : [];

    public bool IsProxySelected(ProxyReference reference) => EnabledProxyReferences.Contains(reference);

    public void ApplyProxyPlan(ProxyFailoverPlan? plan)
    {
        if (plan is not null && _proxyPlanEdits == 0 && !_draftProxyPlanChanged)
        {
            SetProxyPlan(plan);
        }
    }

    public Task SetProxyListSelectionAsync(ProxyReference reference, bool selected, IReadOnlyList<ProxyReference> visibleOrder) =>
        UpdateProxyPlanAsync(plan =>
        {
            var order = plan.Order.Contains(reference) ? plan.Order : [.. plan.Order, reference];
            var disabled = selected ? plan.Disabled.Where(item => item != reference).ToArray()
                : plan.Disabled.Append(reference).Distinct().ToArray();
            var manual = plan.Order.Contains(reference) ? plan.Manual : [.. plan.Manual, reference];
            return PlanInListOrder(plan with { Order = order, Disabled = disabled, Manual = manual }, visibleOrder);
        });

    public Task SetProxyListOrderAsync(IReadOnlyList<ProxyReference> visibleOrder) => UpdateProxyPlanAsync(plan =>
    {
        var newReferences = visibleOrder.Except(plan.Order).ToArray();
        return PlanInListOrder(plan with
        {
            Order = [.. plan.Order, .. newReferences],
            Disabled = [.. plan.Disabled, .. newReferences],
            Manual = [.. plan.Manual, .. newReferences],
        }, visibleOrder);
    });

    private static ProxyFailoverPlan PlanInListOrder(ProxyFailoverPlan plan, IReadOnlyList<ProxyReference> visibleOrder)
    {
        var visible = visibleOrder.ToHashSet();
        var ordered = new Queue<ProxyReference>(visibleOrder.Where(plan.Order.Contains));
        var order = plan.Order.Select(reference => visible.Contains(reference) ? ordered.Dequeue() : reference).ToArray();
        return plan with { Automatic = true, Enabled = order.Any(reference => !plan.Disabled.Contains(reference)), Order = order };
    }

    private ProxyFailoverPlan CurrentProxyPlan()
    {
        if (_proxyPlan is { } plan)
        {
            return plan.Enabled ? plan : plan with { Disabled = plan.Order };
        }

        return SelectedProxyChoice?.Reference is { } reference
            ? new(true, SelectedProxyEnabled, [reference], SelectedProxyEnabled ? [] : [reference], [reference])
            : new(true, false, [], [], []);
    }

    private Task UpdateProxyPlanAsync(Func<ProxyFailoverPlan, ProxyFailoverPlan> update)
    {
        if (ConfigName.Length == 0)
        {
            _draftProxyPlanChanged = true;
            SetProxyPlan(update(CurrentProxyPlan()));
            MarkDirty();
            return Task.CompletedTask;
        }

        _proxyPlanEdits++;
        _proxyPlanSave = SaveProxyPlanAsync(_proxyPlanSave, update);
        return _proxyPlanSave;
    }

    private async Task SaveProxyPlanAsync(Task pending, Func<ProxyFailoverPlan, ProxyFailoverPlan> update)
    {
        try
        {
            await pending;
            var plan = update(CurrentProxyPlan());
            if (await SendProxyPlanAsync(plan) is { } saved)
            {
                SetProxyPlan(saved);
            }
        }
        finally
        {
            _proxyPlanEdits--;
        }
    }

    private async Task<bool> SaveDraftProxyPlanAsync()
    {
        if (!_draftProxyPlanChanged)
        {
            return true;
        }

        var draft = CurrentProxyPlan();
        if (await SendProxyPlanAsync() is not { } current)
        {
            return false;
        }

        var order = current.Order.Concat(draft.Order).Distinct().ToArray();
        var disabled = current.Disabled.Except(draft.Order).Concat(draft.Disabled).ToArray();
        var manual = current.Manual.Concat(draft.Manual.Except(current.Order)).ToArray();
        var updated = PlanInListOrder(current with { Order = order, Disabled = disabled, Manual = manual }, draft.Order);
        if (await SendProxyPlanAsync(updated) is not { } saved)
        {
            return false;
        }

        _draftProxyPlanChanged = false;
        SetProxyPlan(saved);
        return true;
    }

    private async Task<ProxyFailoverPlan?> SendProxyPlanAsync(ProxyFailoverPlan? plan = null)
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

            var saved = JsonSerializer.Deserialize<ProxyFailoverPlan>(ack.Message, IpcJson.Options);
            StatusMessage = saved is null ? Loc.Instance.Get("Proxies_RequestFailed") : string.Empty;
            return saved;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("{0}", ex);
            StatusMessage = Loc.Instance.Get("Proxies_RequestFailed");
            return null;
        }
    }

    private void SetProxyPlan(ProxyFailoverPlan plan)
    {
        if (_proxyPlan is { } current && current.Enabled == plan.Enabled && current.Order.SequenceEqual(plan.Order)
            && current.Disabled.SequenceEqual(plan.Disabled) && current.Manual.SequenceEqual(plan.Manual))
        {
            return;
        }

        _proxyPlan = plan;
        OnPropertyChanged(nameof(ProxyListOrder));
        OnPropertyChanged(nameof(EnabledProxyReferences));
        RefreshProxyDetails();
    }
}
