using System.Globalization;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AmneziaGeo.Ui.ViewModels;

internal partial class ConfigTransportViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInbound))]
    [NotifyPropertyChangedFor(nameof(ShowRouter))]
    [NotifyPropertyChangedFor(nameof(CanEditServicesPort))]
    private bool _isXray;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MtuEditable))]
    [NotifyPropertyChangedFor(nameof(Ipv6Editable))]
    [NotifyPropertyChangedFor(nameof(DnsEditable))]
    [NotifyPropertyChangedFor(nameof(RoutingEditable))]
    [NotifyPropertyChangedFor(nameof(RoutingSwitchTip))]
    [NotifyPropertyChangedFor(nameof(HoldEditable))]
    [NotifyPropertyChangedFor(nameof(SignalEditable))]
    [NotifyPropertyChangedFor(nameof(HoldTip))]
    [NotifyPropertyChangedFor(nameof(SignalTip))]
    [NotifyPropertyChangedFor(nameof(MtuTip))]
    [NotifyPropertyChangedFor(nameof(DnsTip))]
    [NotifyPropertyChangedFor(nameof(Ipv6Tip))]
    [NotifyPropertyChangedFor(nameof(InboundEditable))]
    private ProfileChoice _lockedSettings;

    public bool InboundEditable => !LockedSettings.HasFlag(ProfileChoice.Inbound);

    public bool ShowInbound => !IsXray && InboundAvailable;
    public bool ShowRouter => !IsXray && RouterAvailable;
    public bool CanEditServicesPort => !IsXray;
    public virtual XrayTunEditorViewModel? TunEditor => null;
    public virtual bool CanEditSource => true;
    public bool ShowXrayDnsAddresses => TunEditor?.UseProfileDns == true;
    public int DnsSelection
    {
        get => ShowXrayDnsAddresses ? 4 : VpnDnsMode;
        set
        {
            if (value is < 0 or > 4)
            {
                return;
            }

            if (TunEditor is { } editor)
            {
                editor.UseProfileDns = value == 4;
            }

            if (value < 4)
            {
                VpnDnsMode = value;
            }
        }
    }
    public bool MtuEditable => !LockedSettings.HasFlag(ProfileChoice.Mtu);
    public bool Ipv6Editable => !LockedSettings.HasFlag(ProfileChoice.Ipv6);
    public bool DnsEditable => !LockedSettings.HasFlag(ProfileChoice.Dns);
    public bool RoutingEditable => !ServerListsOnly && !LockedSettings.HasFlag(ProfileChoice.Routing);
    public bool HoldEditable => !LockedSettings.HasFlag(ProfileChoice.Hold);
    public bool SignalEditable => SignalOffered && !LockedSettings.HasFlag(ProfileChoice.Signal);
    public string? MtuTip => MtuEditable ? null : Loc.Instance.Get("Transport_ManagedByServer");
    public string? DnsTip => DnsEditable ? null : Loc.Instance.Get("Transport_ManagedByServer");
    public string? Ipv6Tip => Ipv6Editable ? null : Loc.Instance.Get("Transport_ManagedByServer");
    public string? HoldTip => HoldEditable ? null : Loc.Instance.Get("Transport_ManagedByServer");
    public string? SignalTip => LockedSettings.HasFlag(ProfileChoice.Signal) ? Loc.Instance.Get("Transport_ManagedByServer") : null;

    public void SetXray(bool isXray)
    {
        IsXray = isXray;
    }

    /// <summary>
    /// Обновляет серверные параметры с сохранением несохранённых правок пользователя.
    /// </summary>
    public void ApplyProfile(ConfigEntry entry)
    {
        SetXray(entry.IsXray);
        ShowPolicy(entry);
        LockedSettings = entry.LockedSettings;
        var serverFakeDns = entry.ServerFakeDns && DnsEditable;
        TunEditor?.SetServerMode(serverFakeDns, UseRouting);
        _applying = true;
        try
        {
            if (!MtuEditable || Mtu == _baseMtu && MtuMode == _baseMtuMode)
            {
                var size = entry.MtuMode == Decl.MtuMode.Custom ? entry.Mtu : entry.ResolvedMtu;
                _baseMtuMode = (int)entry.MtuMode;
                _baseMtu = size > 0 ? size.ToString(CultureInfo.InvariantCulture) : "1420";
                MtuMode = _baseMtuMode;
                Mtu = _baseMtu;
            }

            if (!Ipv6Editable || Ipv6Mode == _baseIpv6Mode)
            {
                _baseIpv6Mode = (int)(entry.Ipv6Mode ?? Decl.Ipv6Mode.Auto);
                Ipv6Mode = _baseIpv6Mode;
            }

            if (!RoutingEditable || UseRouting == _baseUseRouting)
            {
                _baseUseRouting = entry.UseRouting;
                UseRouting = _baseUseRouting;
            }

            if (!IsXray && (!InboundEditable || AllowInbound == _baseAllowInbound))
            {
                _baseAllowInbound = entry.AllowInbound;
                _inboundNetwork = entry.InboundNetwork;
                AllowInbound = _baseAllowInbound;
            }

            if (!SignalEditable || AllowSignal == _baseAllowSignal)
            {
                _baseAllowSignal = entry.AllowSignal;
                AllowSignal = _baseAllowSignal;
            }

            if (!HoldEditable || HoldTraffic == _baseHoldTraffic)
            {
                _baseHoldTraffic = entry.HoldTraffic;
                HoldTraffic = _baseHoldTraffic;
            }

            if (!DnsEditable || VpnDnsMode == _baseVpnDnsMode && VpnDns == _baseVpnDns)
            {
                _baseVpnDnsMode = (int)entry.VpnDnsMode;
                _baseVpnDns = entry.VpnDns;
                VpnDnsMode = _baseVpnDnsMode;
                VpnDns = _baseVpnDns;
            }
        }
        finally
        {
            _applying = false;
        }

        if (IsDirty)
        {
            MarkDirty();
        }
    }

    private async Task<bool> SaveProfileChoicesAsync()
    {
        var mtuChanged = MtuMode != _baseMtuMode || !IsMtuReadOnly && Mtu != _baseMtu;
        var mtu = MtuEditable && mtuChanged ? IsMtuReadOnly ? "auto" : Mtu.Trim() : string.Empty;
        var ipv6 = Ipv6Editable && Ipv6Mode != _baseIpv6Mode ? Ipv6Modes.Text((Decl.Ipv6Mode)Ipv6Mode) : string.Empty;
        var routing = RoutingEditable && UseRouting != _baseUseRouting ? UseRouting.ToString() : string.Empty;
        var hold = HoldEditable && HoldTraffic != _baseHoldTraffic ? HoldTraffic.ToString() : string.Empty;
        var signal = SignalEditable && AllowSignal != _baseAllowSignal ? AllowSignal.ToString() : string.Empty;
        var dnsChanged = DnsEditable && (VpnDnsMode != _baseVpnDnsMode || VpnDns != _baseVpnDns);
        var dns = dnsChanged ? Decl.VpnDns.NameOf((Decl.VpnDnsMode)VpnDnsMode) : string.Empty;
        var servers = dnsChanged && !IsVpnDnsReadOnly ? VpnDns.Trim() : string.Empty;
        var args = new[] { ConfigName, mtu, ipv6, routing, hold, signal, dns, servers };
        var command = new IpcCommand(IpcContract.OpSetProfileChoices, args);
        var ack = await _connection.SendCommandAsync(command);
        StatusMessage = ack.Ok ? string.Empty : ack.Message;
        return ack.Ok;
    }
}
