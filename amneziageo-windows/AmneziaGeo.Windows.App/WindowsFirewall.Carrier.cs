using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class WindowsFirewall
{
    private static readonly Guid CarrierLayer = new("5e5bb6e9-f072-464c-b9ab-66f5aeffdffe");
    private bool _carrierConfirmed;
    private WindowsFirewall? _standbyLease;

    internal void PermitStandbyDuringRecovery(IReadOnlyCollection<PeerTransport> endpoints)
    {
        lock (_gate)
        {
            if (_standbyAdapterLuid == 0 || _standbyLease is not null)
            {
                return;
            }

            var guard = new WindowsFirewall(logger) { SublayerKey = CarrierLayer };
            try
            {
                guard.EnsureCarrierLayer();
                var session = new FWPM_SESSION0 { flags = SessionFlagDynamic };
                var code = FwpmEngineOpen0(IntPtr.Zero, RpcCAuthnWinnt, IntPtr.Zero, ref session, out var engine);
                if (code != 0)
                {
                    throw new InvalidOperationException($"Cannot open the standby filter session (0x{code:X8})");
                }

                guard._engine = engine;
                guard.PermitHandoffTransports(endpoints);
                guard.ChangeFilters(() => guard.PermitTunInterface(engine, _standbyAdapterLuid, outboundOnly: true));
                _standbyLease = guard;
            }
            catch (Exception ex)
            {
                guard.Dispose();
                logger.LogWarning(ex, "Cannot permit the standby tunnel during service recovery");
            }
        }
    }

    /// <summary>
    /// Удерживает исходящие соединения от имени агента.
    /// </summary>
    internal static WindowsFirewall? HoldForService(
        ILogger<WindowsFirewall> log,
        IReadOnlyCollection<PeerTransport> endpoints)
    {
        var guard = new WindowsFirewall(log) { SublayerKey = CarrierLayer };
        try
        {
            guard.EnsureCarrierLayer();
            var session = new FWPM_SESSION0 { flags = SessionFlagDynamic };
            var result = FwpmEngineOpen0(IntPtr.Zero, RpcCAuthnWinnt, IntPtr.Zero, ref session, out var engine);
            if (result != 0)
            {
                throw new InvalidOperationException($"Cannot open the agent filter session (0x{result:X8})");
            }

            guard._engine = engine;
            guard.PermitHandoffTransports(endpoints);
            guard.ChangeFilters(guard.InstallCarrierHold);
            return guard;
        }
        catch (Exception ex)
        {
            guard.Dispose();
            log.LogError(ex, "Cannot hold traffic across tunnel service restarts");
            return null;
        }
    }

    private void EnsureCarrierLayer()
    {
        var session = new FWPM_SESSION0();
        var result = FwpmEngineOpen0(IntPtr.Zero, RpcCAuthnWinnt, IntPtr.Zero, ref session, out var engine);
        if (result != 0)
        {
            throw new InvalidOperationException($"Cannot open the carrier sublayer (0x{result:X8})");
        }

        try
        {
            if (!CreateSublayer(engine, CarrierLayer, "AmneziaGeo service recovery", shared: true))
            {
                throw new InvalidOperationException("Failed to register the carrier sublayer");
            }
        }
        finally
        {
            FwpmEngineClose0(engine);
        }
    }

    private void InstallCarrierHold()
    {
        PermitLoopback(_engine);
        PermitDhcpV4(_engine);
        PermitNeighborDiscovery(_engine);
        var app = Environment.ProcessPath ?? throw new InvalidOperationException("Missing VPN agent path");
        PermitService(_engine, app);
        Add(_engine, LayerAleAuthConnectV4, WeightBlock, ActionBlock, 0, [], "Hold IPv4 until VPN service recovery");
        Add(_engine, LayerAleAuthConnectV6, WeightBlock, ActionBlock, 0, [], "Hold IPv6 until VPN service recovery");
    }

    /// <summary>
    /// Передаёт фильтрацию действующей службе на срок её сеанса WFP.
    /// </summary>
    internal bool ConfirmCarrier()
    {
        lock (_gate)
        {
            if (_engine == IntPtr.Zero || _tunnelLuid == 0)
            {
                return false;
            }

            if (_carrierConfirmed)
            {
                return true;
            }

            try
            {
                ChangeFilters(() =>
                {
                    Confirm(LayerAleAuthConnectV4);
                    Confirm(LayerAleAuthConnectV6);
                });
                _carrierConfirmed = true;
                return true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Cannot confirm the active VPN service");
                return false;
            }
        }

        void Confirm(Guid layer)
        {
            var code = AddRaw(_engine, CarrierLayer, layer, WeightLan, ActionPermit, 0, [],
                "Apply the active VPN policy", out _);
            if (code != 0)
            {
                throw new InvalidOperationException($"Cannot confirm the VPN service (0x{code:X8})");
            }
        }
    }
}
