using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;

namespace AmneziaGeo.Ui.ViewModels;

internal partial class ConfigTransportViewModel
{
    private ProxyFailoverPlan? _proxyPlan;
    private Task _proxyPlanSave = Task.CompletedTask;
    private int _proxyPlanEdits;
    private bool _draftProxyPlanChanged;
    private bool _draftProxyUsageChanged;

    public bool HasProxyPlan => _proxyPlan is not null;
    public bool FollowsServerProxyOrder => _proxyPlan?.FollowServerOrder == true;
    public IReadOnlyList<ProxyReference> ProxyListOrder => _proxyPlan?.Order ?? [];
    public IReadOnlyList<ProxyReference> SelectedProxyReferences => _proxyPlan is { } plan
        ? plan.Order.Where(reference => !plan.Disabled.Contains(reference)).ToArray()
        : SelectedProxyChoice?.Reference is { } reference ? [reference] : [];

    public void ApplyProxyPlan(ProxyFailoverPlan? plan)
    {
        if (_proxyPlanEdits == 0 && !_draftProxyPlanChanged && !ReferenceEquals(_proxyPlan, plan))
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

    public Task SetProxyPriorityAsync(ProxyReference reference, int index) => UpdateProxyPlanAsync(plan =>
    {
        var order = plan.Order.Except(plan.Disabled).ToList();
        var current = order.IndexOf(reference);
        if (current < 0 || current == index || index < 0 || index >= order.Count)
        {
            return plan;
        }

        order.RemoveAt(current);
        order.Insert(index, reference);
        return PlanInListOrder(plan, order);
    });

    public Task SetProxyOrderModeAsync(bool followServer) =>
        UpdateProxyPlanAsync(
            plan => plan.FollowServerOrder == followServer ? plan : plan with { FollowServerOrder = followServer },
            followServer ? "server" : "custom");

    private Task SetProxyUsageAsync(bool enabled) =>
        UpdateProxyPlanAsync(plan => plan with { Enabled = enabled }, enabled ? "on" : "off");

    private static ProxyFailoverPlan PlanInListOrder(ProxyFailoverPlan plan, IReadOnlyList<ProxyReference> visibleOrder)
    {
        var visible = visibleOrder.ToHashSet();
        var ordered = new Queue<ProxyReference>(visibleOrder.Where(plan.Order.Contains));
        var order = plan.Order.Select(reference => visible.Contains(reference) ? ordered.Dequeue() : reference).ToArray();
        return plan with { Automatic = true, Enabled = plan.Enabled && order.Any(reference => !plan.Disabled.Contains(reference)), Order = order };
    }

    private ProxyFailoverPlan CurrentProxyPlan()
    {
        if (_proxyPlan is { } plan)
        {
            return plan;
        }

        return SelectedProxyChoice?.Reference is { } reference
            ? new(true, SelectedProxyEnabled, [reference], [], [reference])
            : new(true, false, [], [], []);
    }

    private Task UpdateProxyPlanAsync(Func<ProxyFailoverPlan, ProxyFailoverPlan> update, string? action = null)
    {
        if (ConfigName.Length == 0)
        {
            _draftProxyPlanChanged = true;
            _draftProxyUsageChanged |= action is "on" or "off";
            SetProxyPlan(update(CurrentProxyPlan()));
            MarkDirty();
            return Task.CompletedTask;
        }

        _proxyPlanEdits++;
        _proxyPlanSave = SaveProxyPlanAsync(_proxyPlanSave, update, action);
        return _proxyPlanSave;
    }

    private async Task SaveProxyPlanAsync(
        Task pending,
        Func<ProxyFailoverPlan, ProxyFailoverPlan> update,
        string? action)
    {
        try
        {
            await pending;
            var current = CurrentProxyPlan();
            var plan = update(current);
            if (ReferenceEquals(plan, current))
            {
                return;
            }

            var args = action is null
                ? new[] { ConfigName, JsonSerializer.Serialize(plan, IpcJson.Options), "selection" }
                : new[] { ConfigName, action };
            if (await SendProxyPlanAsync(args) is { } saved)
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
        if (await SendProxyPlanAsync([ConfigName]) is not { } current)
        {
            return false;
        }

        var order = current.Order.Concat(draft.Order).Distinct().ToArray();
        var disabled = current.Disabled.Except(draft.Order).Concat(draft.Disabled).ToArray();
        var manual = current.Manual.Concat(draft.Manual.Except(current.Order)).ToArray();
        var updated = PlanInListOrder(current with { Order = order, Disabled = disabled, Manual = manual }, draft.Order);
        var serialized = JsonSerializer.Serialize(updated, IpcJson.Options);
        var saved = await SendProxyPlanAsync([ConfigName, serialized, "selection"]);
        if (saved is null)
        {
            return false;
        }

        if (_draftProxyUsageChanged)
        {
            saved = await SendProxyPlanAsync([ConfigName, draft.Enabled ? "on" : "off"]);
            if (saved is null)
            {
                return false;
            }
        }

        _draftProxyPlanChanged = false;
        _draftProxyUsageChanged = false;
        SetProxyPlan(saved);
        return true;
    }

    private async Task<ProxyFailoverPlan?> SendProxyPlanAsync(IReadOnlyList<string> args)
    {
        try
        {
            var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpProxyFailover, args));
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

    private void SetProxyPlan(ProxyFailoverPlan? plan)
    {
        if (plan is not null && _proxyPlan is { } current && current.Automatic == plan.Automatic
            && current.Enabled == plan.Enabled && current.FollowServerOrder == plan.FollowServerOrder
            && current.Order.SequenceEqual(plan.Order)
            && current.Disabled.SequenceEqual(plan.Disabled) && current.Manual.SequenceEqual(plan.Manual))
        {
            return;
        }

        _proxyPlan = plan;
        OnPropertyChanged(nameof(HasProxyPlan));
        OnPropertyChanged(nameof(FollowsServerProxyOrder));
        OnPropertyChanged(nameof(ProxyListOrder));
        OnPropertyChanged(nameof(SelectedProxyReferences));
        RefreshProxyDetails();
    }
}
