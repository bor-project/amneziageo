using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// Probe screen: the service a probe measures the speed against.
/// </summary>
internal sealed partial class ProbeSettingsViewModel : ViewModelBase
{
    // Опрашивает агенты без предложения в снимке.
    private const int Attempts = 8;
    private const int GapMs = 1_000;

    private readonly IAgentConnection _connection;
    private readonly UiPreferences _prefs;

    private static readonly ProbeOffer EmptyOffer = new(string.Empty, null, false);

    private bool _active;
    private bool _legacy;
    private string? _legacyTarget;
    private CancellationTokenSource? _legacyRead;

    /// <summary>
    /// ctor
    /// </summary>
    public ProbeSettingsViewModel(IAgentConnection connection, UiPreferences prefs)
    {
        _connection = connection;
        _prefs = prefs;
        // Seed the backing field from prefs without echoing OnChanged.
        _uploadUrl = prefs.ProbeUploadUrl;
        Loc.Instance.CultureChanged += OnCultureChanged;
    }

    /// <summary>
    /// The service a probe uploads a test file to; empty measures against the built-in one.
    /// </summary>
    [ObservableProperty]
    private string _uploadUrl = string.Empty;

    partial void OnUploadUrlChanged(string value)
    {
        _prefs.ProbeUploadUrl = value.Trim();
        _prefs.Save();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UploadDefault))]
    [NotifyPropertyChangedFor(nameof(UploadHint))]
    [NotifyPropertyChangedFor(nameof(ServerMarkState))]
    private ProbeOffer _offer = EmptyOffer;

    /// <summary>
    /// The service used while the field is left empty: the server of the tunnel where it measures itself.
    /// </summary>
    public string UploadDefault => Offer.UploadAuthority is { Length: > 0 } authority
        ? authority
        : ChannelProbe.DefaultUploadUrl;

    /// <summary>
    /// What the server of the selected configuration is, as the sign of the service says it.
    /// </summary>
    public string ServerMarkState => Loc.Instance.Get(Offer.Ours ? "Main_ServerMarkSpeedOn" : "Main_ServerMarkSpeedOther");

    /// <summary>
    /// The line under the field, naming what an empty field falls back to.
    /// </summary>
    public string UploadHint => Offer.UploadAuthority is not null
        ? Loc.Instance.Get("Probe_UploadServiceHintOwn", Offer.Config)
        : Loc.Instance.Get("Probe_UploadServiceHint");

    internal void Apply(StatusSnapshot snapshot)
    {
        if (snapshot.ProbeOffer is { } offer)
        {
            _legacy = false;
            _legacyTarget = null;
            StopLegacyRead();
            Offer = offer;
            return;
        }

        var target = snapshot.Active ? snapshot.BoundTarget ?? snapshot.SelectedTarget : snapshot.SelectedTarget;
        if (_legacy && _legacyTarget == target)
        {
            return;
        }

        _legacy = true;
        _legacyTarget = target;
        StopLegacyRead();
        Offer = EmptyOffer;
        StartLegacyRead();
    }

    internal void SetActive(bool active)
    {
        if (_active == active)
        {
            return;
        }

        _active = active;
        if (active)
        {
            StartLegacyRead();
        }
        else
        {
            StopLegacyRead();
        }
    }

    internal void Reset()
    {
        _legacy = false;
        _legacyTarget = null;
        StopLegacyRead();
        Offer = EmptyOffer;
    }

    private void StartLegacyRead()
    {
        if (!_active || !_legacy || _legacyRead is not null)
        {
            return;
        }

        var read = new CancellationTokenSource();
        _legacyRead = read;
        _ = ReadLegacyOfferAsync(read);
    }

    private void StopLegacyRead()
    {
        var read = _legacyRead;
        _legacyRead = null;
        read?.Cancel();
    }

    private async Task ReadLegacyOfferAsync(CancellationTokenSource read)
    {
        var token = read.Token;
        try
        {
            for (var attempt = 0; attempt < Attempts; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(GapMs, token);
                }

                var command = new IpcCommand(IpcContract.OpServerOffer, []);
                var ack = await _connection.SendCommandAsync(command);
                token.ThrowIfCancellationRequested();
                if (ack.Ok)
                {
                    var (config, offer) = OfferReply.Parse(ack.Message);
                    Offer = ProbeOffer.From(config, offer);
                    if (Offer.UploadAuthority is not null)
                    {
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException ex) when (token.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            if (ReferenceEquals(_legacyRead, read))
            {
                _legacyRead = null;
            }

            read.Dispose();
        }
    }

    private void OnCultureChanged()
    {
        OnPropertyChanged(nameof(UploadHint));
    }
}
