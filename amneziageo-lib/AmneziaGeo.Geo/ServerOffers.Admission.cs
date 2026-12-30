using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed class AdmissionException : InvalidOperationException
{
    /// <summary>
    /// ctor
    /// </summary>
    internal AdmissionException(
        ConnectFailureReason reason = ConnectFailureReason.AdmissionUnavailable)
        : base("Admission_" + reason)
    {
        Reason = reason;
    }

    public ConnectFailureReason Reason { get; }
}

public sealed partial class ServerOffers
{
    private const string Admission = "admission";
    private static readonly TimeSpan DiscoveryBudget = TimeSpan.FromMilliseconds(750);

    /// <summary>
    /// Получает параметры доступа для запуска туннеля.
    /// </summary>
    public async Task<string> AuthorizeConnectionAsync(
        string name,
        string text,
        ServerOffer cached,
        CancellationToken ct,
        Func<string, string?>? read = null,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null)
    {
        ct.ThrowIfCancellationRequested();
        var point = await XrayOrigin.TargetAsync(_store, name, text, ct).ConfigureAwait(false);
        var required = cached.Features.TryGetValue(Admission, out var saved) && !Disabled(saved);
        if (point is not (ServiceTarget or SignedXrayTarget))
        {
            return required ? throw new AdmissionException() : text;
        }

        var generation = ServerOfferStore.CacheGeneration(_store, name);
        var answer = point is SignedXrayTarget signed
            ? await ConnectXrayAsync(signed).ConfigureAwait(false)
            : await ConnectAwgAsync(name, text, (ServiceTarget)point, cached, read, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (answer.Offer is not { Ours: true } offer)
        {
            return WithoutOffer(text, answer, required);
        }

        if (!offer.Features.TryGetValue(Admission, out var admission))
        {
            return text;
        }

        await CheckOriginAsync(name, text, point, generation, read, ct).ConfigureAwait(false);
        if (point is SignedXrayTarget && !Disabled(admission) && !XrayVariantAllowed(offer, text))
        {
            throw new AdmissionException();
        }

        return ApplyAdmission(text, admission);

        async Task<HelloReply> ConnectXrayAsync(SignedXrayTarget target)
        {
            await CheckOriginAsync(name, text, target, generation, read, ct).ConfigureAwait(false);
            var device = await ConnectionDeviceAsync(ct).ConfigureAwait(false);
            return await SignedXrayHello.AskAsync(_store, target, _time, ct, connectionDevice: device, connect: connect)
                .ConfigureAwait(false);
        }
    }

    internal static string WithoutOffer(
        string text,
        HelloReply reply,
        bool required)
    {
        if (required || reply.SignedAnswer?.Status == "revoked")
        {
            throw new AdmissionException();
        }

        return text;
    }

    private async Task<HelloReply> ConnectAwgAsync(
        string name,
        string text,
        ServiceTarget point,
        ServerOffer cached,
        Func<string, string?>? read,
        CancellationToken ct)
    {
        var kept = await ServerOfferStore.KeptAsync(_store, name, text, ct).ConfigureAwait(false);
        var asking = point with { Connecting = true };
        var generation = ServerOfferStore.CacheGeneration(_store, name);
        if (kept is { Offer.Ours: true } && RequiresDevice(kept.Offer))
        {
            await CheckOriginAsync(name, text, point, generation, read, ct).ConfigureAwait(false);
            var device = await ConnectionDeviceAsync(ct).ConfigureAwait(false);
            asking = asking with { AdmissionDevice = device };
        }

        var unknown = !cached.Ours && kept?.Offer.Ours != true
            && point.TlsPin.Length == 0 && point.TlsName.Length == 0
            && !text.Contains(ConfigServices.Line, StringComparison.OrdinalIgnoreCase);
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (unknown)
        {
            probe.CancelAfter(DiscoveryBudget);
        }

        try
        {
            var answer = await AskTunnelAsync(name, text, asking, kept, cached, false, probe.Token).ConfigureAwait(false);
            if (asking.AdmissionDevice is null && answer.Offer is { Ours: true } offer
                && RequiresDevice(offer) && DeviceRequested(offer.Features[Admission]))
            {
                await CheckOriginAsync(name, text, point, generation, read, ct).ConfigureAwait(false);
                var device = await ConnectionDeviceAsync(ct).ConfigureAwait(false);
                asking = asking with { AdmissionDevice = device };
                answer = await AskTunnelAsync(name, text, asking, kept, cached, false, ct).ConfigureAwait(false);
                if (answer.Offer is not { Ours: true } accepted || !accepted.Features.ContainsKey(Admission))
                {
                    throw new AdmissionException();
                }
            }

            return answer;
        }
        catch (OperationCanceledException ex) when (unknown && !ct.IsCancellationRequested && asking.AdmissionDevice is null)
        {
            _note?.Invoke($"{name}: service discovery timed out", ex);
            return new HelloReply(null, false);
        }
        catch (TransportProxyFault ex)
        {
            _note?.Invoke($"{name}: connection check unavailable", ex);
            if (asking.AdmissionDevice is not null)
            {
                throw new AdmissionException();
            }

            return new HelloReply(null, false);
        }
    }

    private async Task<string> ConnectionDeviceAsync(CancellationToken ct)
    {
        try
        {
            return await XrayOrigin.HwidAsync(_store, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            _note?.Invoke("installation identity unavailable", ex);
            throw new AdmissionException(ConnectFailureReason.DeviceIdRequired);
        }
    }

    private async Task CheckOriginAsync(
        string name,
        string text,
        IHelloTarget target,
        long generation,
        Func<string, string?>? read,
        CancellationToken ct)
    {
        var current = read is null
            ? await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false)
            : read(name);
        if (current != text || ServerOfferStore.CacheGeneration(_store, name) != generation)
        {
            throw new AdmissionException();
        }

        var confirmed = await XrayOrigin.TargetAsync(_store, name, current, ct).ConfigureAwait(false);
        if (confirmed?.Mark() != target.Mark())
        {
            throw new AdmissionException();
        }
    }

    private static bool XrayVariantAllowed(ServerOffer offer, string text)
    {
        if (!offer.Features.TryGetValue("xrayProfile", out var profile)
            || !profile.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var fingerprint = XrayHelloVerifier.Fingerprint(text);
        return variants.EnumerateArray().Any(item => item.GetString() == fingerprint);
    }

    private static bool Disabled(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty("bindDevice", out var bind) && bind.ValueKind == JsonValueKind.False
        && value.TryGetProperty("amneziaGeoOnly", out var client) && client.ValueKind == JsonValueKind.False;

    private static bool RequiresDevice(ServerOffer offer) =>
        offer.Features.TryGetValue(Admission, out var value)
        && value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty("bindDevice", out var flag) && flag.ValueKind == JsonValueKind.True;

    private static bool DeviceRequested(JsonElement value) =>
        value.TryGetProperty("error", out var error)
        && error.ValueKind == JsonValueKind.String && error.GetString() == "device-id-required";

    internal static string ApplyAdmission(string text, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new AdmissionException();
        }

        if (value.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            var code = error.ValueKind == JsonValueKind.String ? error.GetString() : null;
            var reason = code switch
            {
                "device-id-required" => ConnectFailureReason.DeviceIdRequired,
                "device-mismatch" => ConnectFailureReason.DeviceMismatch,
                "amneziageo-required" => ConnectFailureReason.AmneziaGeoRequired,
                _ => ConnectFailureReason.AdmissionUnavailable,
            };
            throw new AdmissionException(reason);
        }

        if (Disabled(value))
        {
            return text;
        }

        if (!value.TryGetProperty("credential", out var token) || token.ValueKind != JsonValueKind.String
            || token.GetString() is not { Length: > 0 } credential)
        {
            throw new AdmissionException();
        }

        return XrayClientProfile.IsConfig(text)
            ? XrayLinkCodec.WithCredential(text, credential) ?? throw new AdmissionException()
            : WithPresharedKey(text, credential);
    }

    private static string WithPresharedKey(string text, string credential)
    {
        if (credential.Length != 44 || credential.Any(char.IsWhiteSpace) || !Curve25519.IsKey(credential))
        {
            throw new AdmissionException();
        }

        var lines = text.Split('\n');
        var result = new List<string>(lines.Length + 1);
        var peer = false;
        var found = false;
        foreach (var line in lines)
        {
            var field = line.Trim();
            if (field.StartsWith('['))
            {
                peer = field.Equals("[Peer]", StringComparison.OrdinalIgnoreCase);
                if (peer && found)
                {
                    throw new AdmissionException();
                }

                if (peer)
                {
                    result.Add(line);
                    result.Add($"PresharedKey = {credential}");
                    found = true;
                    continue;
                }
            }

            var equals = field.IndexOf('=');
            if (peer && equals > 0 && field[..equals].Trim().Equals("PresharedKey", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(line);
        }

        return found ? string.Join('\n', result) : throw new AdmissionException();
    }
}
