using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Fleet;
using AmneziaGeo.Ui.Controls;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed partial class TransportProxiesViewModel : ViewModelBase
{
    private readonly IAgentConnection _connection;
    private readonly MainWindowViewModel _host;
    private readonly UiPreferences _prefs;
    private int _openGeneration;
    private int _loadGeneration;
    private IReadOnlyList<ConfigEntry> _configs = [];
    private string? _returnConfig;
    private ConfigTransportViewModel? _configContext;
    private string _targetIdentity = string.Empty;
    private int _contextGeneration;
    private CancellationTokenSource? _catalogueCancellation;
    private IReadOnlyList<TransportProxySummary> _catalogue = [];
    private ProxyReference? _usedProxyReference;
    private readonly Dictionary<ProxyReference, ScopedProbe> _scopedProbes = [];
    private IReadOnlyList<TransportProxySummary> _unavailableProxies = [];
    private IReadOnlyList<ProxyCatalogRefreshFailure> _refreshFailures = [];
    private sealed record ScopedProbe(string Definition, string Target, TransportProxyProbeResult Result);
    public ActionSheetViewModel Sheet => _host.Sheet;
    public string Title => Editor?.Title ?? Loc.Instance.Get("Proxies_Title");
    public string ConfigurationName => _configContext?.ConfigName ?? _returnConfig ?? string.Empty;
    public bool CanAdd => _configContext is not null && ConfigurationName.Length > 0 && !IsRefreshing && !IsCheckingAll;
    public bool IsScoped => _configContext is not null;
    public bool ShowOrderMode => IsCatalogue && _configContext is { ConfigName.Length: > 0, HasProxyPlan: true };
    public int OrderModeIndex => _configContext?.FollowsServerProxyOrder == true ? 0 : 1;
    public bool CanReorder => _configContext?.FollowsServerProxyOrder != true;
    public bool IsCompact => PaneWidth > 0 && PaneWidth < UiLayout.CompactWidth;
    private bool CatalogueIdle => IsCatalogue && IsScoped && !IsCatalogueLoading && !IsRefreshing && !IsCheckingAll && !IsProbing;
    public bool CanRefresh => CatalogueIdle && ConfigurationName.Length > 0;
    public bool CanCheckAll => CatalogueIdle && _configContext is { CanCheckProxyDestination: true } context && _catalogue.Any(context.AllowsProxy);
    [ObservableProperty]
    private bool _isRefreshing;
    [ObservableProperty]
    private bool _isCheckingAll;
    [ObservableProperty]
    private bool _isCatalogueLoading;
    [ObservableProperty]
    private string _catalogueError = string.Empty;
    [ObservableProperty]
    private bool _isDiagnosticsExpanded;
    public bool ShowCatalogueError => IsCatalogue && CatalogueError.Length > 0;
    public bool HasUnavailableProxies => _unavailableProxies.Count > 0;
    public bool HasRefreshFailures => _refreshFailures.Count > 0;
    public bool HasDiagnostics => HasUnavailableProxies || HasRefreshFailures;
    public bool HasMixedDiagnostics => HasUnavailableProxies && HasRefreshFailures;
    public string DiagnosticsTitle => Loc.Instance.Get(HasMixedDiagnostics ? "Proxies_DiagnosticsMixed"
        : HasUnavailableProxies ? "Proxies_DiagnosticsUnavailable" : "Proxies_DiagnosticsRefresh",
        _unavailableProxies.Count + _refreshFailures.Count);
    public string UnavailableProxyDetails => string.Join(Environment.NewLine, _unavailableProxies.Select(one =>
        TransportProxyWords.Address(one.Host, one.Port, one.Path) + " · "
        + TransportProxyWords.Fault(one.Fault.Length == 0 ? "proxy-unavailable" : one.Fault, one.Diagnostic)));
    public string RefreshFailureDetails => string.Join(Environment.NewLine, _refreshFailures.Select(one =>
        Loc.Instance.Get("Proxies_RefreshSourceFailed", one.Config, TransportProxyWords.Fault(one.Code))));
    partial void OnIsCatalogueLoadingChanged(bool value) => RefreshSections();
    partial void OnCatalogueErrorChanged(string value) => RefreshSections();

    public ObservableCollection<TransportProxyItemViewModel> Items { get; } = [];
    public ProxyReference? ReturnReference { get; private set; }
    public bool IsCatalogue => Editor is null && !IsLoading;
    public bool ShowEditor => Editor is not null;
    public bool HasUnsavedChanges => Editor?.IsDirty == true;
    public string UnsavedName => Editor?.Name ?? string.Empty;
    public bool ShowSaveBar => IsActiveSection && Editor?.Editable == true;
    public bool CanSave => Editor is { Editable: true, IsVerified: true, CanUseTransport: true } && !IsSaving;
    public bool CanDelete => Editor is { Editable: true, IsNew: false };
    public bool CanProbe => Editor is { CanUseTransport: true } && ConfigurationName.Length > 0 && !IsProbing && !IsRefreshing && !IsCheckingAll;
    public bool IsEmpty => IsCatalogue && !IsCatalogueLoading && !IsCheckingAll && CatalogueError.Length == 0 && Items.Count == 0;
    public int CatalogColumns => IsCompact ? 1 : 2;

    [ObservableProperty]
    private TransportProxyEditorViewModel? _editor;
    [ObservableProperty]
    private bool _isActiveSection;
    [ObservableProperty]
    private bool _isLoading;
    [ObservableProperty]
    private bool _isSaving;
    [ObservableProperty]
    private bool _isProbing;
    [ObservableProperty]
    private bool _deletePending;
    [ObservableProperty]
    private string _statusMessage = string.Empty;
    [ObservableProperty]
    private double _paneWidth;

    /// <summary>
    /// ctor
    /// </summary>
    public TransportProxiesViewModel(MainWindowViewModel host, IAgentConnection connection, UiPreferences prefs)
    {
        _host = host;
        _connection = connection;
        _prefs = prefs;
        Loc.Instance.CultureChanged += () =>
        {
            foreach (var item in Items)
            {
                item.Refresh();
            }

            Editor?.RefreshWords();
            OnPropertyChanged(nameof(Title));
            RefreshDiagnostics();
        };
    }

    partial void OnIsActiveSectionChanged(bool value) => RefreshEditBar();
    partial void OnPaneWidthChanged(double value)
    {
        OnPropertyChanged(nameof(CatalogColumns));
        OnPropertyChanged(nameof(IsCompact));
        if (Editor is { } editor)
        {
            editor.Compact = value < UiLayout.FieldRowWidth;
        }
    }
    partial void OnIsLoadingChanged(bool value) => RefreshSections();
    partial void OnIsSavingChanged(bool value) => RefreshEditBar();
    partial void OnIsProbingChanged(bool value) => RefreshActions();
    partial void OnIsRefreshingChanged(bool value)
    {
        RefreshActions();
        RefreshDiagnostics();
    }

    partial void OnIsCheckingAllChanged(bool value)
    {
        RefreshSections();
        RefreshDiagnostics();
    }

    partial void OnEditorChanged(TransportProxyEditorViewModel? oldValue, TransportProxyEditorViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.InvalidateVerification();
            oldValue.DirtyChanged -= OnDirtyChanged;
            oldValue.PropertyChanged -= OnEditorPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.Compact = PaneWidth < UiLayout.FieldRowWidth;
            newValue.DirtyChanged += OnDirtyChanged;
            newValue.PropertyChanged += OnEditorPropertyChanged;
        }

        DeletePending = false;
        StatusMessage = string.Empty;
        OnPropertyChanged(nameof(ShowEditor));
        OnPropertyChanged(nameof(Title));
        RefreshSections();
        RefreshEditBar();
    }

    private void OnDirtyChanged(object? sender, EventArgs e) => RefreshEditBar();
    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TransportProxyEditorViewModel.IsVerified) or nameof(TransportProxyEditorViewModel.CanUseTransport))
        {
            RefreshEditBar();
        }
        if (e.PropertyName == nameof(TransportProxyEditorViewModel.Title))
        {
            OnPropertyChanged(nameof(Title));
        }
        if (e.PropertyName == nameof(TransportProxyEditorViewModel.Name))
        {
            OnPropertyChanged(nameof(UnsavedName));
        }
    }

    private void RefreshEditBar()
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(UnsavedName));
        OnPropertyChanged(nameof(ShowSaveBar));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanDelete));
        OnPropertyChanged(nameof(CanProbe));
    }

    private void RefreshSections()
    {
        OnPropertyChanged(nameof(IsCatalogue));
        OnPropertyChanged(nameof(ShowOrderMode));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowCatalogueError));
        RefreshActions();
    }

    private void RefreshActions()
    {
        OnPropertyChanged(nameof(CanAdd));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanCheckAll));
        OnPropertyChanged(nameof(CanProbe));
        RefreshCommand.NotifyCanExecuteChanged();
        CheckAllCommand.NotifyCanExecuteChanged();
    }

    private void RefreshDiagnostics()
    {
        if (!HasDiagnostics && !IsRefreshing && !IsCheckingAll)
        {
            IsDiagnosticsExpanded = false;
        }

        OnPropertyChanged(nameof(HasDiagnostics));
        OnPropertyChanged(nameof(HasMixedDiagnostics));
        OnPropertyChanged(nameof(HasUnavailableProxies));
        OnPropertyChanged(nameof(HasRefreshFailures));
        OnPropertyChanged(nameof(DiagnosticsTitle));
        OnPropertyChanged(nameof(UnavailableProxyDetails));
        OnPropertyChanged(nameof(RefreshFailureDetails));
    }

    private void CancelCatalogueOperation()
    {
        var cancellation = _catalogueCancellation;
        _catalogueCancellation = null;
        cancellation?.Cancel();
        IsRefreshing = false;
        IsCheckingAll = false;
        IsProbing = false;
    }

    private void InvalidateProbeScope()
    {
        _contextGeneration++;
        _unavailableProxies = [];
        _refreshFailures = [];
        IsDiagnosticsExpanded = false;
        CancelCatalogueOperation();
        _scopedProbes.Clear();
        if (_catalogue.Count > 0)
        {
            Apply(_catalogue);
        }
        else
        {
            RefreshDiagnostics();
        }
    }

    public void EnterSection()
    {
        DeletePending = false;
        _ = LoadAsync();
    }

    public void LeaveSection()
    {
        Editor?.InvalidateVerification();
        DetachContext();
        _returnConfig = null;
        DeletePending = false;
        if (Editor?.IsNew == true)
        {
            TryNavigateBack();
        }
    }

    public void Apply(StatusSnapshot snapshot)
    {
        _configs = snapshot.Configs;
        if (snapshot.TransportProxies is { } summaries)
        {
            Apply(summaries);
        }
        else
        {
            var visible = Items.Select(one => one.Summary).ToArray();
            foreach (var row in Items)
            {
                row.ApplyUsage(_configs, visible, _configContext?.ConfigName);
            }
        }

        _ = CheckPendingAsync();
    }

    private void Apply(IReadOnlyList<TransportProxySummary> summaries)
    {
        _catalogue = summaries;
        foreach (var probeReference in _scopedProbes.Keys.ToArray())
        {
            if (!summaries.Any(one => one.Reference == probeReference && _configContext?.AllowsProxy(one) == true
                && TransportProxyWords.Definition(one) == _scopedProbes[probeReference].Definition && _scopedProbes[probeReference].Target == _targetIdentity))
            {
                _scopedProbes.Remove(probeReference);
            }
        }
        var offered = summaries.Select(WithScopedProbe).ToArray();
        _configContext?.RefreshProxyCatalog(offered);
        if (Editor is { Reference: { } reference } editor)
        {
            editor.ApplySummary(offered.FirstOrDefault(one => one.Reference == reference));
        }

        ApplyRows(offered);
    }

    private void ApplyRows(IReadOnlyList<TransportProxySummary> summaries)
    {
        _usedProxyReference = _configContext?.UsedProxyReference;
        _unavailableProxies = [];
        if (_configContext is { } context)
        {
            var used = _usedProxyReference is { } reference
                ? (context.RunningProxy?.Reference == reference
                    ? TransportProxyPresentation.FindRunning(summaries, reference)
                    : TransportProxyPresentation.FindExact(summaries, reference))
                : null;
            _unavailableProxies = summaries.Where(one => one.Reference != used?.Reference && context.AllowsProxy(one)
                && _scopedProbes.TryGetValue(one.Reference, out var probe) && !TransportProxyWords.Verified(probe.Result)).ToArray();
            var selected = context.SelectedProxyReferences.ToHashSet();
            summaries = summaries.Where(one => one.Reference == used?.Reference || selected.Contains(one.Reference)
                    || one.Transport == "quic" && one.Fault == "proxy-platform-unsupported" || IsVerifiedFor(one, context))
                .Select(one => one.Reference == used?.Reference ? DescribeUsedProxy(one, context)
                    : selected.Contains(one.Reference) && one.Fault != "proxy-platform-unsupported" && !IsVerifiedFor(one, context)
                        ? one with { Fault = string.Empty } : one).ToArray();
            var presentReferences = summaries.Select(one => one.Reference).ToHashSet();
            summaries = [.. summaries, .. selected.Except(presentReferences).Select(one =>
                MissingProxy(one, one == used?.Reference ? context.RunningProxy?.Front : null))];
            if (used is null && _usedProxyReference is { } missing && !selected.Contains(missing))
            {
                summaries = [.. summaries, MissingProxy(missing, context.RunningProxy?.Front)];
            }
        }

        if (_prefs.ProxyCardOrder.Count > 0)
        {
            var positions = _prefs.ProxyCardOrder.Select((reference, index) => (reference, index))
                .ToDictionary(item => item.reference, item => item.index);
            summaries = summaries.OrderBy(summary => positions.GetValueOrDefault(summary.Reference, int.MaxValue)).ToArray();
        }

        if (_configContext is { ProxyListOrder.Count: > 0 } orderedContext)
        {
            var byReference = summaries.ToDictionary(summary => summary.Reference);
            var ordered = new Queue<TransportProxySummary>(orderedContext.ProxyListOrder.Where(byReference.ContainsKey).Select(reference => byReference[reference]));
            var orderedReferences = ordered.Select(summary => summary.Reference).ToHashSet();
            summaries = summaries.Select(summary => orderedReferences.Contains(summary.Reference) ? ordered.Dequeue() : summary).ToArray();
        }

        var present = summaries.Select(one => one.Reference).ToHashSet();
        var preview = ListReorder<TransportProxyItemViewModel>.IsPreviewing(Items)
            && present.Count == Items.Count && Items.All(item => present.Contains(item.Reference));
        for (var at = Items.Count - 1; at >= 0; at--)
        {
            if (!present.Contains(Items[at].Reference))
            {
                Items.RemoveAt(at);
            }
        }

        for (var at = 0; at < summaries.Count; at++)
        {
            var summary = summaries[at];
            var row = Items.FirstOrDefault(one => one.Reference == summary.Reference);
            if (row is null)
            {
                Items.Insert(Math.Min(at, Items.Count), new TransportProxyItemViewModel(summary));
            }
            else
            {
                row.Apply(summary);
                var old = Items.IndexOf(row);
                if (old != at && !preview)
                {
                    Items.Move(old, at);
                }
            }
        }

        foreach (var row in Items)
        {
            row.ApplyUsage(_configs, summaries, _configContext?.ConfigName);
            row.SelectionChanged = SelectProxy;
        }
        RefreshSelection();

        RefreshSections();
        RefreshDiagnostics();
    }

    private bool IsVerifiedFor(TransportProxySummary summary, ConfigTransportViewModel context) => context.AllowsProxy(summary)
        && _scopedProbes.TryGetValue(summary.Reference, out var probe) && probe.Target == _targetIdentity
        && probe.Definition == TransportProxyWords.Definition(summary) && TransportProxyWords.Verified(probe.Result);

    private static TransportProxySummary MissingProxy(ProxyReference reference, RunningProxyFront? front) =>
        new(reference, front?.Name ?? reference.Id, front?.Transport ?? string.Empty, front?.Host ?? string.Empty,
            front?.Port ?? 0, front?.Path ?? string.Empty, front?.Local == true, front is null ? [] : [front.Source],
            TransportProxyAvailability.Unavailable, "proxy-missing", Missing: true, Http: front?.Http, Quic: front?.Quic,
            UseCertificate: front?.UseCertificate ?? true);

    private TransportProxySummary DescribeUsedProxy(TransportProxySummary summary, ConfigTransportViewModel context)
    {
        if (summary.Missing || summary.Fault == "proxy-platform-unsupported")
        {
            return summary;
        }

        if (!context.AllowsProxy(summary))
        {
            return summary with { Availability = TransportProxyAvailability.Unavailable, Fault = "proxy-target-denied", Diagnostic = null };
        }

        if (!_scopedProbes.ContainsKey(summary.Reference))
        {
            return summary with { Availability = TransportProxyAvailability.Unknown, Fault = string.Empty, Diagnostic = null, Checked = null };
        }

        return summary is { Availability: not TransportProxyAvailability.Available, Fault.Length: 0 }
            ? summary with { Fault = "proxy-unavailable" } : summary;
    }

    internal async Task ChangeOrderModeAsync(int index)
    {
        if (index is not (0 or 1) || index == OrderModeIndex || !ShowOrderMode || _configContext is not { } context)
        {
            return;
        }

        await context.SetProxyOrderModeAsync(index == 0);
        if (_configContext == context)
        {
            OnPropertyChanged(nameof(OrderModeIndex));
        }
    }

    private void RefreshOrderMode()
    {
        OnPropertyChanged(nameof(ShowOrderMode));
        OnPropertyChanged(nameof(OrderModeIndex));
        OnPropertyChanged(nameof(CanReorder));
        ApplyOrderCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanReorder))]
    private async Task ApplyOrder()
    {
        var visible = Items.Select(item => item.Reference).ToArray();
        if (_configContext is { } context)
        {
            await context.SetProxyListOrderAsync(Items.Where(row => row.IsSelected || IsVerifiedFor(row.Summary, context))
                .Select(row => row.Reference).ToArray());
            if (_configContext == context)
            {
                ApplyRows(_catalogue.Select(WithScopedProbe).ToArray());
            }
            return;
        }

        var included = visible.ToHashSet();
        var ordered = new Queue<ProxyReference>(visible);
        _prefs.ProxyCardOrder = _prefs.ProxyCardOrder.Concat(visible).Distinct()
            .Select(reference => included.Contains(reference) ? ordered.Dequeue() : reference).ToArray();
        _prefs.Save();
    }

    private TransportProxySummary WithScopedProbe(TransportProxySummary summary)
    {
        if (!summary.Missing && summary.Transport == "quic" && _connection is IQuicCapabilitySource { QuicSupported: false })
        {
            return summary with { Availability = TransportProxyAvailability.Unavailable, Fault = "proxy-platform-unsupported", Checked = null, Diagnostic = null };
        }

        return _scopedProbes.TryGetValue(summary.Reference, out var probe)
            ? summary with { Availability = probe.Result.Availability, Fault = probe.Result.Fault, Checked = probe.Result.Checked, Diagnostic = probe.Result.Diagnostic }
            : summary;
    }

    private void KeepScopedProbe(TransportProxySummary summary, TransportProxyProbeResult result, int generation, string target)
    {
        if (generation != _contextGeneration || target != _targetIdentity || _configContext is not { } context
            || !_catalogue.Any(one => one.Reference == summary.Reference && context.AllowsProxy(one)
                && TransportProxyWords.Definition(one) == TransportProxyWords.Definition(summary)))
        {
            return;
        }

        var checkedResult = result with { Checked = result.Checked ?? DateTimeOffset.UtcNow };
        _scopedProbes[summary.Reference] = new(TransportProxyWords.Definition(summary), target, checkedResult);
        context.ApplySelectedProxyCheck(summary, result);
        Apply(_catalogue);
    }

    private Task CheckPendingAsync() => CanCheckAll && _configContext is { } context
        && _catalogue.Any(one => context.AllowsProxy(one) && !_scopedProbes.ContainsKey(one.Reference))
        ? CheckAllCommand.ExecuteAsync(true) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task Refresh()
    {
        if (!CanRefresh || _configContext is not { } context)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _catalogueCancellation = cancellation;
        var generation = _contextGeneration;
        var config = ConfigurationName;
        IsRefreshing = true;
        CatalogueError = string.Empty;
        _scopedProbes.Clear();
        Apply(_catalogue);
        try
        {
            var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpAskServers, [config])).WaitAsync(cancellation.Token);
            if (generation != _contextGeneration || cancellation.IsCancellationRequested)
            {
                return;
            }
            if (TransportProxyWords.Read<List<TransportProxySummary>>(ack) is { } summaries)
            {
                _refreshFailures = [];
                Apply(summaries);
            }
            else if (TransportProxyWords.RefreshResult(ack) is { } result)
            {
                RecordRefreshFailures(context, result.Failures);
                Apply(result.Items);
            }
            else
            {
                RecordRefreshFailures(context, [new(config, ack.Message)]);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (generation == _contextGeneration)
            {
                RecordRefreshFailures(context, [new(config, "hello-timeout")]);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("{0}", ex);
            if (generation == _contextGeneration)
            {
                RecordRefreshFailures(context, [new(config, "hello-refresh-failed")]);
            }
        }
        finally
        {
            if (ReferenceEquals(_catalogueCancellation, cancellation))
            {
                _catalogueCancellation = null;
                IsRefreshing = false;
            }
        }

        await CheckPendingAsync();
    }

    private void RecordRefreshFailures(ConfigTransportViewModel context, IReadOnlyList<ProxyCatalogRefreshFailure> failures)
    {
        _refreshFailures = failures;
        foreach (var failure in failures)
        {
            context.LogProxyRefreshFailure(failure.Config, failure.Code);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheckAll))]
    private async Task CheckAll(bool? pendingOnly)
    {
        if (!CanCheckAll || _configContext is not { ProxyDestination: { } target } context)
        {
            return;
        }

        var candidates = _catalogue.Where(one => context.AllowsProxy(one)
            && (pendingOnly != true || !_scopedProbes.ContainsKey(one.Reference))).ToArray();
        var identity = _targetIdentity;
        var generation = _contextGeneration;
        using var cancellation = new CancellationTokenSource();
        using var slots = new SemaphoreSlim(2, 2);
        _catalogueCancellation = cancellation;
        IsCheckingAll = true;
        if (pendingOnly != true)
        {
            _scopedProbes.Clear();
            Apply(_catalogue);
        }

        var completedInScope = false;
        try
        {
            var probes = candidates.Select(CheckOneAsync).ToList();
            while (probes.Count > 0)
            {
                var completed = await Task.WhenAny(probes);
                probes.Remove(completed);
                var (summary, result) = await completed;
                if (generation != _contextGeneration || !ReferenceEquals(_catalogueCancellation, cancellation))
                {
                    continue;
                }

                if (result is null)
                {
                    result = new(TransportProxyAvailability.Unavailable, "proxy-no-answer", Diagnostic: new("connect", "timeout"));
                    context.LogProxyCheckFailure(summary.Reference, result);
                }

                KeepScopedProbe(summary, result, generation, identity);
            }
        }
        finally
        {
            if (ReferenceEquals(_catalogueCancellation, cancellation))
            {
                _catalogueCancellation = null;
                IsCheckingAll = false;
                completedInScope = generation == _contextGeneration;
            }
        }

        if (completedInScope)
        {
            await CheckPendingAsync();
        }

        async Task<(TransportProxySummary Summary, TransportProxyProbeResult? Result)> CheckOneAsync(TransportProxySummary summary)
        {
            try
            {
                await slots.WaitAsync(cancellation.Token).ConfigureAwait(false);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        return (summary, await context.CheckProxyAsync(summary, target, deadline.Token).ConfigureAwait(false));
                    }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                    {
                        return (summary, null);
                    }
                }
                finally
                {
                    slots.Release();
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return (summary, null);
            }
        }
    }

    [RelayCommand]
    private Task Retry() => LoadAsync();

    private async Task LoadAsync()
    {
        var generation = ++_loadGeneration;
        IsCatalogueLoading = true;
        CatalogueError = string.Empty;
        try
        {
            if (_connection is IQuicCapabilitySource { QuicSupported: null } capabilities)
            {
                await capabilities.CheckQuicSupportAsync();
            }

            if (generation != _loadGeneration)
            {
                return;
            }

            Editor?.RefreshQuicSupport();
            var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpListTransportProxies, []));
            if (generation != _loadGeneration)
            {
                return;
            }

            if (TransportProxyWords.Read<List<TransportProxySummary>>(ack) is { } summaries)
            {
                Apply(summaries);
            }
            else
            {
                CatalogueError = TransportProxyWords.Fault(ack.Message);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("{0}", ex);
            if (generation == _loadGeneration)
            {
                CatalogueError = Loc.Instance.Get("Proxies_RequestFailed");
            }
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsCatalogueLoading = false;
            }
        }

        if (generation == _loadGeneration)
        {
            await CheckPendingAsync();
        }
    }

    [RelayCommand]
    private void Add()
    {
        if (!CanAdd)
        {
            return;
        }
        _openGeneration++;
        IsLoading = false;
        ReturnReference = null;
        Editor = new TransportProxyEditorViewModel(_connection, ownerConfig: ConfigurationName);
    }

    public void OpenForConfiguration(ConfigTransportViewModel context, bool returnHome = false)
    {
        _openGeneration++;
        DetachContext();
        _configContext = context;
        _targetIdentity = context.ProxyTargetIdentity;
        context.PropertyChanged += OnContextPropertyChanged;
        _returnConfig = returnHome ? null : context.ConfigName;
        ReturnReference = null;
        Editor = null;
        IsLoading = false;
        OnPropertyChanged(nameof(ConfigurationName));
        OnPropertyChanged(nameof(CanAdd));
        OnPropertyChanged(nameof(IsScoped));
        RefreshOrderMode();
        Apply(_catalogue);
        _ = LoadAsync();
    }

    private void DetachContext()
    {
        if (_configContext is { } context)
        {
            context.PropertyChanged -= OnContextPropertyChanged;
        }
        _configContext = null;
        _loadGeneration++;
        IsCatalogueLoading = false;
        InvalidateProbeScope();
        OnPropertyChanged(nameof(IsScoped));
        OnPropertyChanged(nameof(CanAdd));
        RefreshOrderMode();
    }

    private void OnContextPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConfigTransportViewModel.StatusMessage))
        {
            CatalogueError = _configContext?.StatusMessage ?? string.Empty;
        }
        if (e.PropertyName is nameof(ConfigTransportViewModel.FollowsServerProxyOrder) or nameof(ConfigTransportViewModel.ConfigName))
        {
            RefreshOrderMode();
        }

        if (e.PropertyName == nameof(ConfigTransportViewModel.ProxyListOrder)
            || e.PropertyName == nameof(ConfigTransportViewModel.UsedProxyReference) && _usedProxyReference != _configContext?.UsedProxyReference)
        {
            ApplyRows(_catalogue.Select(WithScopedProbe).ToArray());
        }
        else if (e.PropertyName is nameof(ConfigTransportViewModel.SelectedProxyChoice) or nameof(ConfigTransportViewModel.SelectedProxyReferences))
        {
            RefreshSelection();
        }
        if (_configContext is { } context && _targetIdentity != context.ProxyTargetIdentity)
        {
            _targetIdentity = context.ProxyTargetIdentity;
            Editor?.InvalidateVerification();
            InvalidateProbeScope();
            _ = CheckPendingAsync();
        }
    }

    private void SelectProxy(TransportProxyItemViewModel item, bool enabled) => _ = SetProxySelectedAsync(item, enabled);

    internal async Task SetProxySelectedAsync(TransportProxyItemViewModel item, bool enabled)
    {
        if (_configContext is { } context && Items.Contains(item) && (!enabled || IsVerifiedFor(item.Summary, context)))
        {
            await context.SetProxyListSelectionAsync(item.Reference, enabled, Items.Select(row => row.Reference).ToArray());
        }

        RefreshSelection();
    }

    internal IReadOnlyList<TunnelSlotChoice> PriorityChoices()
    {
        var count = _configContext?.SelectedProxyReferences.Count ?? 0;
        var slots = Enumerable.Range(TunnelRoles.Lead, count);
        return slots.Select(slot => new TunnelSlotChoice(slot, FleetConfigItemViewModel.Word(slot))).ToArray();
    }

    internal Task SetPriorityAsync(TransportProxyItemViewModel item, int slot)
    {
        if (!CanReorder || _configContext is not { } context || !Items.Contains(item) || !item.IsSelected)
        {
            return Task.CompletedTask;
        }

        var index = slot - TunnelRoles.Lead;
        return context.SetProxyPriorityAsync(item.Reference, index);
    }

    private void RefreshSelection()
    {
        var choices = _configContext?.SelectedProxyReferences ?? [];
        var positions = choices.Select((reference, index) => (reference, slot: index + TunnelRoles.Lead))
            .ToDictionary(item => item.reference, item => item.slot);
        foreach (var row in Items)
        {
            var slot = positions.GetValueOrDefault(row.Reference);
            var selectable = _configContext is { } context && IsVerifiedFor(row.Summary, context);
            row.ApplySelection(slot >= TunnelRoles.Lead, selectable);
            row.ApplyPriority(slot);
        }
    }

    public async Task OpenReferenceAsync(ProxyReference reference, string? returnConfig)
    {
        _returnConfig = returnConfig;
        var summary = TransportProxyPresentation.FindRunning(Items.Select(one => one.Summary).ToArray(), reference);
        if (Items.FirstOrDefault(one => one.Reference == summary?.Reference) is { } row)
        {
            await OpenCard(row);
        }
    }

    [RelayCommand]
    private async Task OpenCard(TransportProxyItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var generation = ++_openGeneration;
        ReturnReference = item.Reference;
        StatusMessage = string.Empty;
        if (!item.Summary.Local || item.Summary.Missing)
        {
            Editor = new TransportProxyEditorViewModel(_connection, summary: item.Summary, ownerConfig: ConfigurationName);
            return;
        }

        IsLoading = true;
        var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpGetTransportProxy,
            [JsonSerializer.Serialize(item.Reference, IpcJson.Options)]));
        if (generation != _openGeneration)
        {
            return;
        }

        IsLoading = false;
        if (TransportProxyWords.Read<CatalogTransportProxy>(ack) is { Local: true } local)
        {
            Editor = new TransportProxyEditorViewModel(_connection, local, item.Summary, ConfigurationName);
        }
        else
        {
            StatusMessage = TransportProxyWords.Fault(ack.Message);
        }
    }

    public bool TryNavigateBack() => TryNavigateBack(checkPending: true);

    private bool TryNavigateBack(bool checkPending)
    {
        if (Editor is null && !IsLoading)
        {
            if (_configContext is null)
            {
                return false;
            }
            if (_returnConfig is not { } owner)
            {
                _host.NavHomeCommand.Execute(null);
                return true;
            }
            DetachContext();
            _returnConfig = null;
            _host.ReturnFromTransportProxy(owner);
            return true;
        }

        _openGeneration++;
        CancelCatalogueOperation();
        Editor = null;
        IsLoading = false;
        if (checkPending)
        {
            _ = CheckPendingAsync();
        }
        if (_configContext is null && _returnConfig is { } config)
        {
            _returnConfig = null;
            _host.ReturnFromTransportProxy(config);
        }

        return true;
    }

    [RelayCommand]
    private async Task SaveSection()
    {
        if (Editor is not { } editor || IsSaving)
        {
            return;
        }

        IsSaving = true;
        try
        {
            var reconnect = editor.ConnectionChanged && _host.Config.UsesRunningProxy(editor.Reference)
                || _host.Config.RunningProxyTargetChanged(editor.Reference, editor.TargetPermissionChanged);
            if (await editor.CommitAsync())
            {
                ReturnReference = editor.Reference;
                if (reconnect)
                {
                    _host.ArmReconnectPrompt();
                }

                TryNavigateBack(checkPending: false);
                await LoadAsync();
            }
        }
        finally
        {
            IsSaving = false;
            RefreshEditBar();
        }
    }

    [RelayCommand]
    private void CancelSection()
    {
        if (Editor?.IsNew == true)
        {
            TryNavigateBack();
            return;
        }

        Editor?.Revert();
        DeletePending = false;
        RefreshEditBar();
    }

    [RelayCommand]
    private void RequestDelete() => DeletePending = true;

    [RelayCommand]
    private void CancelDelete() => DeletePending = false;

    [RelayCommand]
    private async Task Delete()
    {
        if (Editor is not { Editable: true, Reference: { } reference } || IsSaving)
        {
            return;
        }

        var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpRemoveTransportProxy,
            [JsonSerializer.Serialize(reference, IpcJson.Options)]));
        if (!ack.Ok)
        {
            StatusMessage = TransportProxyWords.Fault(ack.Message);
            return;
        }

        TryNavigateBack(checkPending: false);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task Probe()
    {
        if (Editor is not { } editor || IsProbing || !CanProbe)
        {
            return;
        }

        IsProbing = true;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _catalogueCancellation = cancellation;
        var generation = _contextGeneration;
        var identity = _targetIdentity;
        var summary = _catalogue.FirstOrDefault(one => one.Reference == editor.Reference);
        try
        {
            var context = _configContext;
            await editor.CheckAsync(ConfigurationName, context?.ProxyDestination, cancellation.Token);
            if (context is not null && Editor == editor && generation == _contextGeneration && editor.LastProbeResult is { } result)
            {
                context.LogProxyCheckFailure(editor.Reference, result);
                if (!editor.IsDirty && summary is not null && context.ProxyDestination is not null)
                {
                    KeepScopedProbe(summary, result, generation, identity);
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_catalogueCancellation, cancellation))
            {
                _catalogueCancellation = null;
                IsProbing = false;
            }
        }
    }

    public void Reset()
    {
        _catalogue = [];
        DetachContext();
        _openGeneration++;
        _loadGeneration++;
        _returnConfig = null;
        _configs = [];
        IsCatalogueLoading = false;
        CatalogueError = string.Empty;
        Editor = null;
        Items.Clear();
        IsLoading = false;
        RefreshSections();
    }
}
