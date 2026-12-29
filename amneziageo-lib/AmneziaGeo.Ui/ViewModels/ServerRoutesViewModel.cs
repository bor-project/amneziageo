using AmneziaGeo.Decl;
using AmneziaGeo.Localization;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed class ServerRoutesViewModel : ViewModelBase
{
    private bool _local;
    private bool _waiting;
    private OfferedRoutes? _routes;

    /// <summary>
    /// ctor
    /// </summary>
    public ServerRoutesViewModel(
        string profile,
        string? revision,
        bool local,
        Func<Task> retry)
    {
        Profile = profile;
        Revision = revision;
        _local = local;
        RetryCommand = new AsyncRelayCommand(retry);
    }

    internal string Profile { get; }
    internal string? Revision { get; }
    public IAsyncRelayCommand RetryCommand { get; }
    public bool Ready => !_waiting && _routes?.State == "ready";
    public bool CanRetry => !_waiting && _routes?.State == "failed";
    public string Status => Loc.Instance.Get(StatusKey);
    public string Source => Loc.Instance.Get(_routes?.Source == "inline" ? "ServerRoutes_Inline" : "ServerRoutes_Remote");
    public string Date => _routes?.Updated.ToLocalTime().ToString("g") ?? string.Empty;
    public string Dns => _routes is { Dns.Length: > 0 } ? string.Join(", ", _routes.Dns) : Loc.Instance.Get("ServerRoutes_None");
    public string FakeDns => _routes is { FakeDns: true } routes
        ? Loc.Instance.Get("ServerRoutes_On") + " · " + string.Join(", ", routes.Pools)
        : Loc.Instance.Get("ServerRoutes_Off");
    public IReadOnlyList<string> Addresses => _routes?.Addresses ?? [];
    public bool Empty => Addresses.Count == 0;

    private string StatusKey => _waiting ? "ServerRoutes_Loading" : _routes?.State switch
    {
        "failed" => OfferedRoutes.Unavailable,
        "pending" => "ServerRoutes_Loading",
        "removed" => "ServerRoutes_Removed",
        "ready" when _local => "ServerRoutes_Local",
        "ready" => "ServerRoutes_Active",
        _ => "ServerRoutes_Missing",
    };

    internal void SetRouting(bool local)
    {
        if (_local != local)
        {
            _local = local;
            OnPropertyChanged(nameof(Status));
        }
    }

    internal void Begin()
    {
        _waiting = true;
        RefreshWords();
    }

    internal void Display(OfferedRoutes? routes)
    {
        _routes = routes;
        _waiting = false;
        RefreshWords();
    }

    internal void RefreshWords() => OnPropertyChanged(string.Empty);
}
