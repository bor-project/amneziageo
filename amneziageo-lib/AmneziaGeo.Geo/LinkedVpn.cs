using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed record LinkedVpnNode(string Id, string Host, int Port, bool Original);

public sealed record LinkedVpnPlan(string Catalog, string Profiles, string[] Order);

internal sealed record VpnEntry(Guid Server, string Id, LinkedProfile Profile);

internal sealed record VpnEntries(long Revision, VpnEntry[] Entries);

public static partial class LinkedVpn
{
    public const string Original = "original";

    private sealed record Choice(LinkedVpnNode Node, VpnEntry Entry, ProfileStamp Stamp);

    private sealed record Verified(LinkedNodes Nodes, Choice[] Choices)
    {
        public string OrderKey => "vpn-order:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{Nodes.Issuer:N}:{Nodes.Member}:{Nodes.ClientKey}"))));
    }

    public static Task<LinkedVpnNode[]> ListAsync(IStateStore store, string name, string text, CancellationToken ct) =>
        ListAsync(store, name, text, ct, forDial: false);

    public static Task<LinkedVpnNode[]> DialNodesAsync(IStateStore store, string name, string text, CancellationToken ct) =>
        ListAsync(store, name, text, ct, forDial: true);

    private static async Task<LinkedVpnNode[]> ListAsync(IStateStore store, string name, string text, CancellationToken ct, bool forDial)
    {
        var verified = forDial
            ? await ReadForDialAsync(store, name, text, ct).ConfigureAwait(false)
            : await ReadAsync(store, name, text, ct).ConfigureAwait(false);
        var order = await OrderAsync(store, verified, ct).ConfigureAwait(false);
        return Ordered(text, verified, order);
    }

    public static LinkedVpnNode[] List(LinkedVpnPlan? plan, string text) =>
        Ordered(text, Read(plan, text), plan?.Order ?? []);

    /// <summary>
    /// Сопоставляет подключённый узел с каталогом текущего профиля.
    /// </summary>
    public static VpnPriorityEntry? ConfirmedNode(
        LinkedVpnPlan? plan,
        string text,
        RunningTransportProxy transport,
        VpnPriorityEntry? connected)
    {
        if (connected is null || transport.Reference is not null
            || transport.TargetHost != connected.Host || transport.TargetPort != connected.Port)
        {
            return null;
        }

        if (connected.Id != Original)
        {
            return connected;
        }

        if (plan is null || !MatchesOriginal(text, transport))
        {
            return null;
        }

        var verified = Read(plan, text);
        return verified is null ? null : connected;
    }

    private static bool MatchesOriginal(string text, RunningTransportProxy transport) =>
        transport.Reference is null && ConfigServices.Host(text) == transport.TargetHost
        && ConfigServices.EndpointPort(text) == transport.TargetPort
        && ConfigServices.Target(text)?.ServerKey == transport.ServerKey;

    /// <summary>
    /// Подтверждает исходный узел работающего туннеля по подписанному каталогу.
    /// </summary>
    public static async Task<VpnPriorityEntry?> ConfirmOriginalAsync(
        IStateStore store,
        string name,
        RunningTransportProxy transport,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var generation = ServerOfferStore.CacheGeneration(store, name);
        using var lease = await ServerOfferStore.EnterCacheWriteAsync(store, name, generation, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return null;
        }

        var text = await store.GetConfigTextAsync(name, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(text) || !MatchesOriginal(text, transport))
        {
            return null;
        }

        var verified = await ReadForDialAsync(store, name, text, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return verified is null ? null : new VpnPriorityEntry(Original, transport.TargetHost, transport.TargetPort);
    }

    public static async Task<LinkedVpnPlan?> ExportAsync(IStateStore store, string name, string text, CancellationToken ct)
    {
        var verified = await ReadForDialAsync(store, name, text, ct).ConfigureAwait(false);
        if (verified is not { Choices.Length: > 0 })
        {
            return null;
        }

        var order = await OrderAsync(store, verified, ct).ConfigureAwait(false);
        var entries = new VpnEntries(verified.Nodes.Revision, [.. verified.Choices.Select(choice => choice.Entry)]);
        return new LinkedVpnPlan(JsonSerializer.Serialize(verified.Nodes, LinkedProfileReader.Json),
            JsonSerializer.Serialize(entries, LinkedProfileReader.Json), order);
    }

    public static async Task<bool> PrioritizeAsync(
        IStateStore store,
        string name,
        string text,
        string id,
        int index,
        CancellationToken ct)
    {
        var position = index.ToString(CultureInfo.InvariantCulture);
        var command = new IpcCommand(IpcContract.OpPrioritizeVpnNode, [name, id, position]);
        var catalog = await CatalogAsync(store, name, text, command, ct).ConfigureAwait(false);
        return catalog is not null;
    }

    private static async Task<string[]> OrderAsync(IStateStore store, Verified? verified, CancellationToken ct)
    {
        if (verified is null)
        {
            return [];
        }

        var saved = await store.GetSettingAsync(verified.OrderKey, ct).ConfigureAwait(false);
        return saved?.Split('\n', 129, StringSplitOptions.RemoveEmptyEntries) ?? [];
    }

    private static LinkedVpnNode[] Ordered(string text, Verified? verified, string[] order)
    {
        var source = new LinkedVpnNode(Original, ConfigServices.Host(text), ConfigServices.EndpointPort(text), true);
        if (verified is null)
        {
            return [source];
        }

        return [.. verified.Choices.Select(choice => choice.Node).Prepend(source)
            .OrderBy(node => Rank(node.Id))];

        int Rank(string id)
        {
            var position = Array.IndexOf(order, id);
            return position < 0 ? int.MaxValue : position;
        }
    }

    private static async Task<Verified?> ReadForDialAsync(IStateStore store, string name, string text, CancellationToken ct)
    {
        var verified = await ReadAsync(store, name, text, ct).ConfigureAwait(false);
        if (verified is not { Choices.Length: > 0 })
        {
            return null;
        }

        var selection = await TransportProxyCatalog.For(store).SelectionAsync(name, ct).ConfigureAwait(false);
        return selection.Enabled && (selection.Reference is not null || selection.Automatic) ? null : verified;
    }

    private static async Task<Verified?> ReadAsync(IStateStore store, string name, string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var offer = await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false);
        return Read(offer, text);
    }

    private static Verified? Read(LinkedVpnPlan? plan, string text)
    {
        if (plan is not { Catalog.Length: > 0, Profiles.Length: > 0 })
        {
            return null;
        }

        try
        {
            using var catalog = JsonDocument.Parse(plan.Catalog);
            using var profiles = JsonDocument.Parse(plan.Profiles);
            return Read(new ServerOffer("1", string.Empty, new Dictionary<string, JsonElement>
            {
                [LinkedNodes.Feature] = catalog.RootElement,
                [LinkedNodes.VpnFeature] = profiles.RootElement,
            }), text);
        }
        catch (JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return null;
        }
    }

    public static async Task<bool> IsRemovedAsync(
        IStateStore store,
        string name,
        string? activeId,
        CancellationToken ct,
        string? text = null)
    {
        ct.ThrowIfCancellationRequested();
        if (activeId is null or "" or Original)
        {
            return false;
        }

        var generation = ServerOfferStore.CacheGeneration(store, name);
        using var lease = await ServerOfferStore.EnterCacheWriteAsync(store, name, generation, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return false;
        }

        text ??= await store.GetConfigTextAsync(name, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var kept = await ServerOfferStore.KeptAsync(store, name, text, ct).ConfigureAwait(false);
        if (kept is not { Heard: true, Misses: 0, Foreign: 0, Offer.Ours: true })
        {
            return false;
        }

        var verified = Read(kept.Offer, text, requireComplete: true);
        return verified is not null && !verified.Choices.Any(choice => choice.Node.Id == activeId);
    }

    private static Verified? Read(ServerOffer offer, string text, bool requireComplete = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (offer.Arguments(LinkedNodes.VpnFeature) is not { ValueKind: JsonValueKind.Object } raw
            || LinkedNodes.Read(offer, now) is not { } nodes || ConfigServices.Target(text) is not { } target
            || target.ServerKey != nodes.ServerKey || !Curve25519.IsKey(target.PrivateKey)
            || Curve25519.PublicOf(target.PrivateKey) != nodes.ClientKey)
        {
            return null;
        }

        try
        {
            if (raw.Deserialize<VpnEntries>(LinkedProfileReader.Json) is not { Entries.Length: <= 128 } list
                || list.Revision != nodes.Revision)
            {
                return null;
            }

            var matching = list.Entries.Where(entry => entry is not null).GroupBy(entry => (entry.Server, entry.Id));
            var choices = new List<Choice>();
            foreach (var group in matching)
            {
                if (group.Count() == 1 && Verify(nodes, group.First(), now) is { } choice)
                {
                    choices.Add(choice);
                }
            }

            if (requireComplete)
            {
                var catalog = offer.Features[LinkedNodes.Feature];
                var expected = nodes.Nodes.Count(node => node.Role == "amnezia" && node.Id != "profile");
                if (!catalog.TryGetProperty("nodes", out var declared) || declared.ValueKind != JsonValueKind.Array
                    || declared.GetArrayLength() != nodes.Nodes.Length
                    || expected != choices.Count || list.Entries.Length != choices.Count)
                {
                    return null;
                }
            }

            return choices.Count == 0 && !requireComplete ? null : new Verified(nodes, [.. choices]);
        }
        catch (JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return null;
        }
    }

    private static Choice? Verify(LinkedNodes nodes, VpnEntry entry, DateTimeOffset now)
    {
        try
        {
            if (entry.Profile is not { Proof: { } proof, MemberId: > 0 } profile
                || !LinkedProfileReader.Valid(profile) || profile.ClientPublicKey != nodes.ClientKey
                || !Curve25519.IsKey(profile.ServerPublicKey)
                || nodes.Nodes.SingleOrDefault(item => item.Server == entry.Server && item.Role == "amnezia"
                    && item.Id != "profile" && item.Id == entry.Id) is not { } node
                || profile.Host != node.Host || profile.Port != node.Port
                || LinkedProfileReader.Verify<ProfileStamp>(proof, nodes with { Issuer = node.Server, SigningKey = node.SigningKey })
                    is not { Purpose: "profile-v1", Role: "amnezia", Binding.Length: 64 } stamp
                || stamp.Issuer != node.Server || stamp.Member != profile.MemberId
                || stamp.Vpn.ToString(CultureInfo.InvariantCulture) != node.Id
                || stamp.Revision > now.UtcTicks + 3 * TimeSpan.TicksPerMinute || stamp.Revision < now.UtcTicks - TimeSpan.TicksPerDay
                || !stamp.Binding.All(char.IsAsciiHexDigit)
                || stamp.Digest != Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    profile with { Proof = null }, LinkedProfileReader.Json))))
            {
                return null;
            }

            return new Choice(new LinkedVpnNode($"{node.Server:N}:{node.Id}", node.Host, node.Port, false), entry, stamp);
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return null;
        }
    }

    public static Task<string?> ResolveAsync(IStateStore store, string name, string text, string id, CancellationToken ct,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null) =>
        ResolveWithAsync(store, name, text, id, ct,
            (point, claim, token) => ServerHello.AskVpnAsync(point, claim, connect, token));

    public static Task<string?> ResolveAsync(
        LinkedVpnPlan? plan,
        string text,
        string id,
        CancellationToken ct,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null,
        TimeSpan? helloTimeout = null) =>
        ResolveAsync(() => Task.FromResult(Read(plan, text)), text, id, ct,
            (point, claim, token) => ServerHello.AskVpnAsync(point, claim, connect, token, helloTimeout));

    internal static Task<string?> ResolveWithAsync(IStateStore store, string name, string text, string id, CancellationToken ct,
        Func<ServiceTarget, JsonElement, CancellationToken, Task<JsonElement?>> ask) =>
        ResolveAsync(() => ReadForDialAsync(store, name, text, ct), text, id, ct, ask);

    private static async Task<string?> ResolveAsync(Func<Task<Verified?>> read, string text, string id, CancellationToken ct,
        Func<ServiceTarget, JsonElement, CancellationToken, Task<JsonElement?>> ask)
    {
        ct.ThrowIfCancellationRequested();
        if (id == Original)
        {
            return text;
        }

        if (await read().ConfigureAwait(false) is not { } verified
            || verified.Choices.FirstOrDefault(one => one.Node.Id == id) is not { } choice)
        {
            return null;
        }

        var profile = choice.Entry.Profile;
        var point = new ServiceTarget(profile.Host, profile.Port, ConfigServices.Target(text)!.PrivateKey, profile.ServerPublicKey)
        {
            TakesSignal = false,
            TakesRoutingSignal = false,
        };
        var claim = JsonSerializer.SerializeToElement(new
        {
            issuer = verified.Nodes.Issuer,
            choice.Entry.Id,
            member = profile.MemberId,
            choice.Stamp.Revision,
            choice.Stamp.Digest,
            profile.Proof,
        }, LinkedProfileReader.Json);
        try
        {
            var config = await VpnDialProfile.ResolveAsync(point, profile, choice.Stamp,
                () => ask(point, claim, ct), ct).ConfigureAwait(false);
            if (config is null || await read().ConfigureAwait(false) is not { } latest
                || latest.Nodes.Issuer != verified.Nodes.Issuer || latest.Nodes.Member != verified.Nodes.Member
                || !latest.Choices.Any(one => one.Node == choice.Node && one.Stamp == choice.Stamp))
            {
                return null;
            }

            return config;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is JsonException or CryptographicException
            or FormatException or ArgumentException or IOException or HttpRequestException or OperationCanceledException
            or WgConfigFormatException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return null;
        }
    }
}
