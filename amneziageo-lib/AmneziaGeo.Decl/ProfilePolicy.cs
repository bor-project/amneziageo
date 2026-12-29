using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProfileSection(string Id, int Version, bool Required, string Hash, string Value)
{
    internal ProfileChoice Choice => Id switch
    {
        "mtu" => ProfileChoice.Mtu,
        "ipv6" => ProfileChoice.Ipv6,
        "routing" => ProfileChoice.Routing,
        "hold" => ProfileChoice.Hold,
        "inbound" => ProfileChoice.Inbound,
        _ => ProfileChoice.None,
    };

    internal bool Valid(string protocol)
    {
        if (Version != 1 || !XraySignedMessage.ValidDigest(Hash))
        {
            return false;
        }

        var valid = Choice switch
        {
            ProfileChoice.Mtu => Value == "auto" || Value.Length == 4 &&
                int.TryParse(Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mtu) && mtu is >= 1280 and <= 1500,
            ProfileChoice.Ipv6 => Value is "auto" or "on" or "off",
            ProfileChoice.Routing => Value is "0" or "1",
            ProfileChoice.Hold => Value == "1" || !Required && Value == "0",
            ProfileChoice.Inbound => protocol == "awg" && Value == "0",
            _ => false,
        };
        var canonical = $"{Id}\n1\n{(Required ? "1" : "0")}\n{Value}";
        return valid && Hash == XraySignedMessage.Digest(canonical);
    }

    internal ConfigTransport Apply(ConfigTransport source)
    {
        switch (Choice)
        {
            case ProfileChoice.Mtu:
                return Value == "auto" ? source with { MtuMode = MtuMode.Auto }
                    : source with { MtuMode = MtuMode.Custom, Mtu = int.Parse(Value, CultureInfo.InvariantCulture) };
            case ProfileChoice.Ipv6:
                var mode = Ipv6Modes.Read(Value);
                return source with { Ipv6Mode = mode, UseIpv6 = mode == Ipv6Mode.On };
            case ProfileChoice.Routing:
                return source with { UseRouting = Value == "1" };
            case ProfileChoice.Hold:
                return source with { HoldTraffic = Value == "1" };
            case ProfileChoice.Inbound:
                return source with { AllowInbound = false, InboundNetwork = false };
            default:
                return source;
        }
    }
}

/// <summary>
/// Проверяет секции настроек одного профиля.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProfilePolicy(
    Guid Issuer,
    string Profile,
    string Protocol,
    long Revision,
    ProfileSection[] Sections)
{
    public const string Header = "X-AG-Settings";
    public const string Feature = "clientSettings";
    internal const string Pending = "clientSettingsPending";

    public static ProfilePolicy? Read(JsonElement element)
    {
        var policy = XraySignedMessage.Parse<ProfilePolicy>(element);
        if (policy is not { Revision: > 0, Protocol: "awg" or "xray", Profile.Length: > 0 and <= 80, Sections.Length: <= 5 }
            || policy.Issuer == Guid.Empty)
        {
            return null;
        }

        var seen = ProfileChoice.None;
        foreach (var section in policy.Sections)
        {
            if (section is null || !section.Valid(policy.Protocol) || (seen & section.Choice) != 0)
            {
                return null;
            }

            seen |= section.Choice;
        }

        Array.Sort(policy.Sections, static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        return policy;
    }

    public static ProfilePolicy? Decode(string? payload)
    {
        if (payload is not { Length: > 0 and <= 4096 })
        {
            return null;
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(payload);
        var document = XraySignedMessage.Document(bytes);
        return document is { } raw ? Read(raw) : null;
    }

    public string Encode() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    public bool Matches(Guid issuer, string profile, string protocol) =>
        Issuer == issuer && Profile == profile && Protocol == protocol;

    public bool SameContent(ProfilePolicy? previous) =>
        previous is not null && Matches(previous.Issuer, previous.Profile, previous.Protocol)
            && Sections.SequenceEqual(previous.Sections);

    public bool Accepts(ProfilePolicy? previous) =>
        previous is null || Matches(previous.Issuer, previous.Profile, previous.Protocol)
            && (Revision > previous.Revision || Revision == previous.Revision && SameContent(previous));

    private bool BoundTo(IHelloTarget point)
    {
        if (point is SignedXrayTarget signed)
        {
            var profile = signed.Ticket.Profile.ToString("D");
            return Matches(signed.Ticket.Issuer, profile, "xray");
        }

        var parts = Profile.Split('/');
        return point is ServiceTarget && Protocol == "awg" && parts is ["awg", _, _]
            && Positive(parts[1]) && Positive(parts[2]);
    }

    private static bool Positive(string part) =>
        long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            && part[0] != '0';

    public static ServerOffer Reconcile(
        ServerOffer incoming,
        ServerOffer? previous,
        IHelloTarget target)
    {
        var last = previous?.Policy;
        var current = incoming.Policy;
        if (current is not null && current.BoundTo(target) && current.Accepts(last))
        {
            return incoming.WithPolicy(current, false);
        }

        if (last is null && !incoming.Features.ContainsKey(Feature))
        {
            return incoming;
        }

        return incoming.WithPolicy(last, true);
    }
}
