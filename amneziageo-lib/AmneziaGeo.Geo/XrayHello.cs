#if DEBUG
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

internal static class XrayHello
{
    internal static async Task<HelloReply> AskAsync(
        XrayHelloTarget target,
        Action<string, Exception?>? note,
        CancellationToken ct)
    {
        try
        {
            using var stream = File.OpenRead(target.Path);
            if (stream.Length > 4 * 1024 * 1024)
            {
                return new HelloReply(null, false, "hello-bad-answer");
            }

            using var map = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (map.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new HelloReply(null, false, "hello-bad-answer");
            }

            if (!map.RootElement.TryGetProperty(target.Fingerprint, out var answer))
            {
                return new HelloReply(null, true);
            }

            var payload = answer.GetRawText();
            var offer = ServerOffer.Parse(payload);
            if (!offer.Ours)
            {
                return new HelloReply(null, false, "hello-bad-answer");
            }

            var features = new Dictionary<string, JsonElement>(offer.Features, StringComparer.Ordinal);
            features.Remove(ServerOffer.WebSocketFeature);
            features.Remove(ServerOffer.ProxiesFeature);
            features.Remove(ServerOffer.ProxiesV2Feature);
            features.Remove(LinkedNodes.Feature);
            features.Remove(LinkedNodes.VpnFeature);
            features.Remove(LinkedNodes.Access);
            features.Remove("vpnTransport");
            var filtered = new ServerOffer(offer.Version, offer.Client, features);
            return new HelloReply(filtered, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            note?.Invoke("Xray hello unavailable", ex);
            return new HelloReply(null, false, "hello-unavailable");
        }
    }
}
#endif
