using System;
using System.Threading.Tasks;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed partial class XrayTunEditorViewModel : ViewModelBase, IEditScope
{
    private const string DefaultJson = """
        {
          "sniffing": {
            "enabled": true,
            "destOverride": ["http", "tls", "quic"],
            "routeOnly": true
          }
        }
        """;
    private readonly IAgentConnection _connection;
    private readonly string _name;
    private XrayTunOptions _baseline = XrayTunOptions.Default;
    private bool _applying;
    private bool _serverDefault;

    [ObservableProperty]
    private bool _serverFakeDnsAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustom))]
    private int _configurationMode;

    [ObservableProperty]
    private string _configuration = DefaultJson;

    [ObservableProperty]
    private int _dnsSource;

    [ObservableProperty]
    private int _fakeDnsMode;

    [ObservableProperty]
    private int _sniffingMode;

    [ObservableProperty]
    private bool _useProfileDns;

    [ObservableProperty]
    private string _directDns = string.Empty;

    [ObservableProperty]
    private string _remoteDns = string.Empty;

    [ObservableProperty]
    private string _bootstrapDns = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _showAdvanced;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayTunEditorViewModel(IAgentConnection connection, string name)
    {
        _connection = connection;
        _name = name;
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ConfigurationMode) or nameof(Configuration) or nameof(DnsSource)
                or nameof(FakeDnsMode) or nameof(SniffingMode) or nameof(UseProfileDns) or nameof(DirectDns)
                or nameof(RemoteDns) or nameof(BootstrapDns))
            {
                RefreshDirty();
            }
        };
    }

    public event EventHandler? DirtyChanged;
    public bool IsCustom => ConfigurationMode == 1;
    public bool IsDirty => Snapshot() != _baseline;

    [RelayCommand]
    private void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;

    public void SetServerMode(bool available, bool useRouting)
    {
        var unchanged = FakeDnsMode == (int)DisplayedMode;
        ServerFakeDnsAvailable = available;
        _serverDefault = available && !useRouting;
        if (unchanged)
        {
            FakeDnsMode = (int)DisplayedMode;
        }
    }

    private XrayFakeDnsMode DisplayedMode => _baseline switch
    {
        { FakeDns: XrayFakeDnsMode.Off, FakeDnsDisabled: false } when _serverDefault => XrayFakeDnsMode.Server,
        { FakeDns: XrayFakeDnsMode.Server } when !ServerFakeDnsAvailable => XrayFakeDnsMode.Off,
        _ => _baseline.FakeDns,
    };

    public void Apply(XrayTunOptions? settings)
    {
        var value = settings ?? XrayTunOptions.Default;
        if (IsDirty || value == _baseline)
        {
            return;
        }

        _baseline = value;
        Revert();
    }

    public bool CanCommit() => true;

    public void CaptureBaseline()
    {
        _baseline = Snapshot();
        RefreshDirty();
    }

    public void Revert()
    {
        _applying = true;
        try
        {
            ConfigurationMode = _baseline.CustomJson.Length == 0 ? 0 : 1;
            Configuration = _baseline.CustomJson.Length == 0 ? DefaultJson : _baseline.CustomJson;
            DnsSource = _baseline.UseJsonDns ? 1 : 0;
            FakeDnsMode = (int)DisplayedMode;
            SniffingMode = (int)_baseline.Sniffing;
            UseProfileDns = _baseline.UseProfileDns;
            DirectDns = _baseline.DirectDns;
            RemoteDns = _baseline.RemoteDns;
            BootstrapDns = _baseline.BootstrapDns;
        }
        finally
        {
            _applying = false;
        }

        RefreshDirty();
    }

    public async Task<bool> CommitAsync()
    {
        var settings = Snapshot();
        var serialized = settings.Write();
        var command = new IpcCommand(IpcContract.OpSetXrayTun, [_name, serialized]);
        var reply = await _connection.SendCommandAsync(command);
        if (!reply.Ok)
        {
            StatusMessage = reply.Message;
            return false;
        }

        _baseline = settings;
        RefreshDirty();
        return true;
    }

    private XrayTunOptions Snapshot()
    {
        var json = IsCustom ? Configuration.Trim() : string.Empty;
        var useJsonDns = IsCustom && DnsSource == 1;
        var direct = DirectDns.Trim();
        var remote = RemoteDns.Trim();
        var bootstrap = BootstrapDns.Trim();
        var chosen = (XrayFakeDnsMode)FakeDnsMode;
        var unchanged = chosen == DisplayedMode;
        var fakeDns = unchanged ? _baseline.FakeDns : chosen;
        var sniffing = (XraySniffingMode)SniffingMode;
        return new XrayTunOptions(json, useJsonDns, fakeDns, sniffing, direct, remote, bootstrap, UseProfileDns)
        {
            FakeDnsDisabled = unchanged ? _baseline.FakeDnsDisabled : chosen == XrayFakeDnsMode.Off,
        };
    }

    private void RefreshDirty()
    {
        if (_applying)
        {
            return;
        }

        StatusMessage = string.Empty;
        OnPropertyChanged(nameof(IsDirty));
        DirtyChanged?.Invoke(this, EventArgs.Empty);
    }
}
