using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AmneziaGeo.Ui.ViewModels;

internal partial class ConfigTransportViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPolicySource))]
    private string _policySource = string.Empty;

    public bool HasPolicySource => PolicySource.Length > 0;

    [ObservableProperty]
    private bool _policyPending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMandatorySettings))]
    private string _mandatorySettings = string.Empty;

    public bool HasMandatorySettings => MandatorySettings.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSuggestedSettings))]
    private string _suggestedSettings = string.Empty;

    public bool HasSuggestedSettings => SuggestedSettings.Length > 0;

    private void ShowPolicy(ConfigEntry entry)
    {
        var policy = entry.Policy;
        var protocol = entry.IsXray ? "Xray" : "AmneziaWG";
        var source = string.IsNullOrWhiteSpace(entry.Endpoint) ? protocol : $"{protocol} · {entry.Endpoint}";
        PolicySource = policy is null ? string.Empty
            : policy.Revision == 0 ? source
            : Loc.Instance.Get("ProfilePolicy_Version", source, policy.Revision);
        PolicyPending = policy?.Pending == true;
        MandatorySettings = Describe(policy, true);
        SuggestedSettings = Describe(policy, false);
    }

    private static string Describe(ConfigPolicy? policy, bool required)
    {
        if (policy is null)
        {
            return string.Empty;
        }

        var rows = new List<string>();
        foreach (var section in policy.Sections)
        {
            if (section.Required != required || section.Id == "inbound" && !InboundAvailable)
            {
                continue;
            }

            var key = section.Id switch
            {
                "mtu" => "Main_TunnelMtuLabel",
                "ipv6" => "Main_UseIpv6Title",
                "routing" => "Main_UseRoutingTitle",
                "hold" => "Main_HoldTrafficTitle",
                "inbound" => "Main_InboundTitle",
                _ => null,
            };
            if (key is null)
            {
                continue;
            }

            var name = Loc.Instance.Get(key);
            var value = section.Value switch
            {
                "auto" => Loc.Instance.Get("Main_MtuModeAuto"),
                "1" or "on" => Loc.Instance.Get("Transport_Ipv6Yes"),
                "0" or "off" => Loc.Instance.Get("Transport_Ipv6No"),
                _ => section.Value,
            };
            rows.Add($"{name} · {value}");
        }

        return string.Join(Environment.NewLine, rows);
    }
}
