using System.Text.Json;

using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

/// <summary>
/// Ответ агента и что за ним стоит: счётчики и переписанные конфигурации.
/// </summary>
public sealed record SubscriptionOutcome(IpcAck Ack, int Added, int Updated, int Gone, IReadOnlyList<string> Rewritten, string Name = "")
{
    /// <summary>
    /// Конфигурации, которые подписка сняла.
    /// </summary>
    public IReadOnlyList<string> Dropped { get; init; } = [];

    /// <summary>
    /// Профили для переподключения активных туннелей.
    /// </summary>
    public IReadOnlyList<string> Reconnect { get; init; } = Rewritten;

    internal static SubscriptionOutcome From(
        IpcAck ack,
        SubscriptionResult result,
        string name = "")
    {
        return new SubscriptionOutcome(ack, result.Added, result.Updated, result.Gone, result.Rewritten, name)
        {
            Dropped = result.Dropped,
            Reconnect = result.Reconnect,
        };
    }

    /// <summary>
    /// Адрес ответил не как панель AmneziaGeo.
    /// </summary>
    public bool Foreign { get; init; }

    /// <summary>
    /// Ответ без единого изменения.
    /// </summary>
    public static SubscriptionOutcome Of(IpcAck ack)
    {
        return new SubscriptionOutcome(ack, 0, 0, 0, []);
    }
}

/// <summary>
/// Операции подписок, одни на все агенты: разбор аргументов, порядок действий и ответы платформа не
/// переписывает, у неё своя только библиотека конфигураций.
/// </summary>
public sealed class SubscriptionService(GeoHttp http, IStateStore store, ISubscriptionLibrary library)
{
    public bool XrayImportEnabled { get; init; }
    public ServerOffers? Offers { get; init; }

    /// <summary>
    /// Заводит подписку по адресу и читает её сразу. Аргументы: адрес, необязательное имя и необязательное имя
    /// единственной конфигурации, которую подписка принесёт.
    /// </summary>
    public async Task<SubscriptionOutcome> AddAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return SubscriptionOutcome.Of(new IpcAck(false, "add-subscription requires a url"));
        }

        var url = args[0].Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            var problem = IpcMessage.Key("Agent_SubscriptionBadUrl");
            var invalid = new IpcAck(false, problem);
            return SubscriptionOutcome.Of(invalid);
        }

        var name = args.Count > 1 && !string.IsNullOrWhiteSpace(args[1]) ? args[1].Trim() : uri.Host;
        var soleName = args.Count > 2 && !string.IsNullOrWhiteSpace(args[2]) ? args[2].Trim() : null;
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        if (PersonalInvitation.LooksLike(url))
        {
            if (name == uri.Host && subscriptions.Any(item => item.Name == name))
            {
                var taken = subscriptions.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                name = SubscriptionMerge.Unique(name, taken);
            }

            var enrollment = new Subscription(name, url);
            var reader = Refresher();
            var synced = await reader.FirstReadAsync(enrollment, soleName, ct, XrayImportEnabled).ConfigureAwait(false);
            var savedName = synced.PersonalName ?? name;
            var message = synced.Ok ? IpcMessage.Key("Agent_SubscriptionAdded", savedName, synced.Added)
                : synced.Error == XrayLinkCodec.ImportUnavailableMessageKey ? IpcMessage.Key(synced.Error)
                : Failure(synced.Error);
            var ack = new IpcAck(synced.Ok, message) { SubscriptionSaved = synced.PersonalName is not null };
            return SubscriptionOutcome.From(ack, synced, savedName);
        }

        var sameUrl = subscriptions.FirstOrDefault(item => Uri.TryCreate(item.Url, UriKind.Absolute, out var saved)
            && saved == uri && saved.UserInfo == uri.UserInfo);
        var adopted = subscriptions.FirstOrDefault(item =>
            (item.FromHello || SubscriptionCodec.IsMixed(url) && !SubscriptionCodec.IsMixed(item.Url))
            && SubscriptionCodec.SameFeed(item.Url, url));
        if (adopted is not null && XrayImportEnabled)
        {
            var service = Refresher();
            var promoted = await service.AdoptAsync(adopted, url, ct).ConfigureAwait(false);
            var reason = Failure(promoted.Error);
            var ack = new IpcAck(promoted.Ok, reason);
            return SubscriptionOutcome.From(ack, promoted, adopted.Name);
        }

        if (sameUrl?.Personal is not null)
        {
            var missing = IpcMessage.Key("Agent_SubscriptionBadUrl");
            var refusal = new IpcAck(false, missing);
            return SubscriptionOutcome.Of(refusal);
        }

        if (sameUrl is not null)
        {
            var members = await store.ListSubscriptionMembersAsync(sameUrl.Name, ct).ConfigureAwait(false);
            foreach (var member in members.Where(one => one.Present))
            {
                var text = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
                if (XrayClientProfile.IsConfig(text))
                {
                    if (!XrayImportEnabled)
                    {
                        var refusal = ProfileImport.XrayImportRefusal();
                        return SubscriptionOutcome.Of(refusal) with { Name = sameUrl.Name };
                    }

                    var refreshed = await RefreshAsync([sameUrl.Name], ct).ConfigureAwait(false);
                    return refreshed with { Name = sameUrl.Name };
                }
            }
        }

        var existing = sameUrl ?? subscriptions.FirstOrDefault(item => item.Name == name);
        if (existing is not null)
        {
            return SubscriptionOutcome.Of(new IpcAck(false, IpcMessage.Key("Agent_SubscriptionNameTaken", existing.Name)));
        }

        // Первое чтение проверяет источник подписки.
        var subscription = new Subscription(name, url);
        var refresher = Refresher();
        var result = await refresher.FirstReadAsync(subscription, soleName, ct, XrayImportEnabled).ConfigureAwait(false);
        if (result.Error == XrayLinkCodec.ImportUnavailableMessageKey)
        {
            var refusal = ProfileImport.XrayImportRefusal();
            return SubscriptionOutcome.Of(refusal) with { Name = name };
        }

        if (!result.Ok)
        {
            var failure = Failure(result.Error);
            var refusal = IpcMessage.TryParse(failure, out _, out _) ? failure : result.Foreign
                ? IpcMessage.Key("Agent_SubscriptionForeign", name)
                : IpcMessage.Key("Agent_SubscriptionFailed", name, result.Error);
            return SubscriptionOutcome.Of(new IpcAck(false, refusal)) with { Name = name, Foreign = result.Foreign };
        }

        return new SubscriptionOutcome(
            new IpcAck(true, IpcMessage.Key("Agent_SubscriptionAdded", name, result.Added)),
            result.Added,
            result.Updated,
            result.Gone,
            result.Rewritten,
            name);
    }

    private static long DisplayMoment(Subscription item)
    {
        if (item.LastError.Length == 0 && item.LinkedAppliedAt is { } applied
            && (item.CheckedAt is null || applied > item.CheckedAt))
        {
            return applied.ToUnixTimeSeconds();
        }

        return item.CheckedAt?.ToUnixTimeSeconds() ?? 0;
    }

    /// <summary>
    /// Обновляет расход открытой персональной подписки.
    /// </summary>
    public async Task<IpcAck> ListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args is [IpcContract.SubscriptionUsage, var name, var offered])
        {
            var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            var held = subscriptions.SingleOrDefault(item => item.Name == name && item.Offered == offered);
            if (held is { Personal.State: "allowed", Fault.Length: 0 })
            {
                var refresher = Refresher();
                await refresher.RefreshUsageAsync(held, ct).ConfigureAwait(false);
            }
        }

        return await ListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Отдаёт подписки списком записей в JSON.
    /// </summary>
    public async Task<IpcAck> ListAsync(CancellationToken ct)
    {
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        var entries = subscriptions.Select(item => new SubscriptionEntry(
            item.Name,
            item.Url,
            item.Title,
            item.IntervalHours,
            item.Upload,
            item.Download,
            item.Total,
            item.Expires?.ToUnixTimeSeconds() ?? 0,
            DisplayMoment(item),
            item.LastError,
            members.Count(member => Belongs(member, item.Name) && member.Present),
            members.Count(member => Belongs(member, item.Name) && !member.Present),
            item.Stale,
            item.Offered,
            item.Fault,
            item.FaultDetail)
        {
            Personal = PersonalStatus.Read(item, members),
        });

        return new IpcAck(true, JsonSerializer.Serialize(entries, IpcJson.Options));
    }

    /// <summary>
    /// Перечитывает названную подписку, а без имени - все. Переписанные конфигурации возвращаются
    /// вызвавшему: применить их к работающему туннелю - его дело.
    /// </summary>
    public async Task<SubscriptionOutcome> RefreshAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var wanted = args.Count > 0 && !string.IsNullOrWhiteSpace(args[0])
            ? subscriptions.Where(item => string.Equals(item.Name, args[0].Trim(), StringComparison.Ordinal)).ToList()
            : [.. subscriptions];
        if (wanted.Count == 0)
        {
            return SubscriptionOutcome.Of(new IpcAck(false, IpcMessage.Key("Agent_SubscriptionUnknown", args.Count > 0 ? args[0] : string.Empty)));
        }

        var refresher = Refresher();
        var added = 0;
        var updated = 0;
        var gone = 0;
        var error = string.Empty;
        var rewritten = new List<string>();
        var reconnect = new List<string>();
        var dropped = new List<string>();
        foreach (var subscription in wanted)
        {
            var result = await refresher.RefreshAsync(subscription, ct).ConfigureAwait(false);
            added += result.Added;
            updated += result.Updated;
            gone += result.Gone;
            rewritten.AddRange(result.Rewritten);
            reconnect.AddRange(result.Reconnect);
            dropped.AddRange(result.Dropped);
            if (!result.Ok && error.Length == 0)
            {
                error = Failure(result.Error);
            }
        }

        var ack = error.Length > 0
            ? new IpcAck(false, error)
            : new IpcAck(true, IpcMessage.Key("Agent_SubscriptionRefreshed", added, updated, gone));

        return new SubscriptionOutcome(ack, added, updated, gone, rewritten) { Dropped = dropped, Reconnect = reconnect };
    }

    public async Task<SubscriptionOutcome> RetryProfileAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count != 2 || string.IsNullOrWhiteSpace(args[0])
            || !Guid.TryParseExact(args[1], "D", out var id) || id == Guid.Empty)
        {
            var invalid = new IpcAck(false, "configuration-update-invalid");
            return SubscriptionOutcome.Of(invalid);
        }

        var name = args[0].Trim();
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var source = subscriptions.SingleOrDefault(item => item.Name == name);
        if (source is not { Personal: not null, Fault.Length: 0 })
        {
            var stale = new IpcAck(false, "configuration-update-stale");
            return SubscriptionOutcome.Of(stale);
        }

        var reader = Refresher();
        var result = await reader.RetryProfileAsync(source, id, ct).ConfigureAwait(false);
        var message = result.Ok
            ? IpcMessage.Key("Agent_SubscriptionRefreshed", result.Added, result.Updated, result.Gone)
            : Failure(result.Error);
        var ack = new IpcAck(result.Ok, message);
        return SubscriptionOutcome.From(ack, result, name);
    }

    /// <summary>
    /// Checks the revision offered to one configuration.
    /// </summary>
    public async Task<SubscriptionOutcome> CheckForConfigAsync(string config, CancellationToken ct, bool autoApply = false)
    {
        var member = (await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false)).FirstOrDefault(one => one.ConfigName == config);
        var subscription = (await store.ListSubscriptionsAsync(ct).ConfigureAwait(false)).FirstOrDefault(one => one.Name == member?.Subscription);
        var refresher = Refresher();
        if (subscription is null)
        {
            var linked = await refresher.RefreshStandaloneAsync(config, !autoApply, ct).ConfigureAwait(false);
            return new(new IpcAck(linked.Ok, Failure(linked.Error)), 0, linked.Updated, 0, linked.Rewritten);
        }
        var text = await library.TextAsync(config, ct).ConfigureAwait(false);
        var kept = autoApply ? await ServerOfferStore.KeptAsync(store, config, text, ct).ConfigureAwait(false) : null;
        var initial = subscription.Personal is not null
            ? autoApply
            : member is { Issuer.Length: > 0 } && (subscription.Revision.Length == 0 || subscription.CacheScope.Length == 0);
        var started = kept?.Asked ?? DateTimeOffset.UtcNow;
        var result = initial || subscription.Personal is null && kept is { Heard: true, Misses: 0 } && kept.Offer.Subscription() is { ConfigurationRevision.Length: 64 }
            ? await refresher.AutoRefreshAsync(subscription.Name, started, ct, onlyConfig: config).ConfigureAwait(false)
            : await refresher.CheckForConfigAsync(subscription, config, ct).ConfigureAwait(false);
        var reason = Failure(result.Error);
        var ack = new IpcAck(result.Ok, reason);
        return SubscriptionOutcome.From(ack, result);
    }

    /// <summary>
    /// Checks subscription configuration updates.
    /// </summary>
    public async Task<SubscriptionOutcome> CheckAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var wanted = subscriptions.Where(one => args.Count == 0 || one.Name == args[0]).ToArray();
        if (wanted.Length == 0)
        {
            return SubscriptionOutcome.Of(new IpcAck(false, "unknown-subscription"));
        }
        var dropped = new List<string>();
        var error = string.Empty;
        foreach (var subscription in wanted)
        {
            var result = await Refresher().CheckAsync(subscription, ct).ConfigureAwait(false);
            dropped.AddRange(result.Dropped);
            if (!result.Ok)
            {
                error = Failure(result.Error);
                break;
            }
        }
        return new(new IpcAck(error.Length == 0, error), 0, 0, dropped.Count, []) { Dropped = dropped };
    }

    /// <summary>
    /// Applies a confirmed configuration update.
    /// </summary>
    public async Task<SubscriptionOutcome> ApplyAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count is not (2 or 3))
        {
            return SubscriptionOutcome.Of(new IpcAck(false, "apply-config-update requires a configuration and revision"));
        }
        var member = (await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false)).SingleOrDefault(one => one.ConfigName == args[0]);
        var subscription = (await store.ListSubscriptionsAsync(ct).ConfigureAwait(false)).SingleOrDefault(one => one.Name == member?.Subscription);
        var expectedBase = args.Count == 3 ? args[2] : null;
        var result = subscription is null
            ? await Refresher().RefreshStandaloneAsync(args[0], false, ct, args[1], expectedBase).ConfigureAwait(false)
            : await Refresher().ApplyAsync(subscription, args[0], args[1], ct, expectedBase).ConfigureAwait(false);
        var reason = Failure(result.Error);
        var ack = new IpcAck(result.Ok, reason);
        return SubscriptionOutcome.From(ack, result);
    }

    /// <summary>
    /// Снимает подписку, а со вторым аргументом "configs" - и приведённые ею конфигурации. Имена
    /// работающих конфигураций отбивают снос вместе с ними.
    /// </summary>
    public async Task<IpcAck> RemoveAsync(IReadOnlyList<string> args, IReadOnlyCollection<string> running, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "remove-subscription requires a name");
        }

        var name = args[0].Trim();
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        if (!subscriptions.Any(item => string.Equals(item.Name, name, StringComparison.Ordinal)))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_SubscriptionUnknown", name));
        }

        var members = await store.ListSubscriptionMembersAsync(name, ct).ConfigureAwait(false);
        var withConfigs = args.Count > 1 && string.Equals(args[1], "configs", StringComparison.OrdinalIgnoreCase);
        var held = withConfigs
            ? members.FirstOrDefault(member => running.Contains(member.ConfigName, StringComparer.Ordinal))?.ConfigName
            : null;
        if (held is not null)
        {
            return new IpcAck(false, $"config {held} is running; disconnect first");
        }

        await store.RemoveSubscriptionAsync(name, ct).ConfigureAwait(false);
        if (Offers is { } offers)
        {
            await offers.ApplySubscriptionsAsync(library, ct).ConfigureAwait(false);
        }

        var names = await library.NamesAsync(ct).ConfigureAwait(false);
        foreach (var member in members)
        {
            // Настройки узла, которого подписка уже убрала, держать больше не для чего.
            if (withConfigs || !names.Contains(member.ConfigName, StringComparer.Ordinal))
            {
                await library.RemoveAsync(member.ConfigName, ct).ConfigureAwait(false);
            }
        }

        return new IpcAck(true, IpcMessage.Key("Agent_SubscriptionRemoved", name));
    }

    /// <summary>
    /// Адрес подписки, из которой пришла конфигурация; пустая строка, если она пришла не оттуда.
    /// </summary>
    public async Task<IpcAck> ConfigUrlAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "config-subscription requires a name");
        }

        var name = args[0].Trim();
        var member = (await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.ConfigName, name, StringComparison.Ordinal));
        if (member is null)
        {
            return new IpcAck(true, string.Empty);
        }

        var subscription = (await store.ListSubscriptionsAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.Name, member.Subscription, StringComparison.Ordinal));
        var url = subscription?.Personal is null ? subscription?.Url ?? string.Empty : string.Empty;
        return new IpcAck(true, url);
    }

    /// <summary>
    /// Конфигурации, которые несёт подписка и которые она всё ещё несёт.
    /// </summary>
    public async Task<IReadOnlyList<string>> MembersAsync(string subscription, CancellationToken ct)
    {
        var members = await store.ListSubscriptionMembersAsync(subscription, ct).ConfigureAwait(false);
        return [.. members.Where(member => member.Present).Select(member => member.ConfigName)];
    }

    /// <summary>
    /// Конфигурации, чьи серверы спрашивают перед чтением подписок: принесённые названной подпиской, а без имени - все.
    /// </summary>
    public async Task<IReadOnlyList<(string Config, string? Text)>> HelloTargetsAsync(
        IReadOnlyList<string> args,
        IReadOnlyList<(string Config, string? Text)> every,
        CancellationToken ct)
    {
        if (args.Count == 0 || string.IsNullOrWhiteSpace(args[0]))
        {
            return every;
        }

        var members = await MembersAsync(args[0].Trim(), ct).ConfigureAwait(false);
        return [.. every.Where(target => members.Contains(target.Config, StringComparer.Ordinal))];
    }

    /// <summary>
    /// Подписки, которым по их интервалу пора обновиться.
    /// </summary>
    public async Task<IReadOnlyList<Subscription>> DueAsync(int fallbackHours, DateTimeOffset now, CancellationToken ct)
    {
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        return [.. subscriptions.Where(item => Due(item, fallbackHours, now))];
    }

    /// <summary>
    /// Пора ли перечитывать подписку: свой интервал сервера, а без него - заданный настройкой.
    /// </summary>
    public static bool Due(Subscription subscription, int fallbackHours, DateTimeOffset now)
    {
        return RefreshAt(subscription, fallbackHours) <= now;
    }

    private static DateTimeOffset? RefreshAt(Subscription subscription, int fallbackHours)
    {
        if (subscription.CheckedAt is not { } checkedAt)
        {
            return DateTimeOffset.MinValue;
        }

        if (subscription.Personal is { Retry: true } && checkedAt < DateTimeOffset.MaxValue.AddMinutes(-1))
        {
            return checkedAt.AddMinutes(1);
        }

        var hours = subscription.IntervalHours > 0 ? subscription.IntervalHours : fallbackHours;
        var utc = checkedAt.ToUniversalTime();
        var available = DateTimeOffset.MaxValue - utc;
        return hours > 0 && hours <= available.Ticks / TimeSpan.TicksPerHour ? utc.AddHours(hours) : null;
    }

    /// <summary>
    /// Refreshes subscriptions that are due and returns the next refresh time.
    /// </summary>
    public async Task<DateTimeOffset?> RefreshDueAsync(
        int fallbackHours,
        ServerOffers offers,
        Func<string, Task> offerChanged,
        Func<SubscriptionOutcome, Task> applied,
        CancellationToken ct)
    {
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var due = subscriptions.Where(item => Due(item, fallbackHours, now))
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        if (due.Count > 0)
        {
            var targets = new List<(string Config, string? Text)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in due)
            {
                var members = await store.ListSubscriptionMembersAsync(name, ct).ConfigureAwait(false);
                foreach (var member in members)
                {
                    if (member.Present && seen.Add(member.ConfigName))
                    {
                        var text = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
                        if (text is not null)
                        {
                            targets.Add((member.ConfigName, text));
                        }
                    }
                }
            }

            await RefreshSelectedAsync(offers, targets, Selected, offerChanged, applied, ct).ConfigureAwait(false);
            subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        }

        var finished = DateTimeOffset.UtcNow;
        var retry = finished.AddMinutes(15);
        return subscriptions.Select(item =>
        {
            var next = RefreshAt(item, fallbackHours);
            return next <= finished && Selected(item) ? retry : next;
        }).Min();

        bool Selected(Subscription item) => due.Contains(item.Name) && Due(item, fallbackHours, now);
    }

    /// <summary>
    /// Refreshes installed configurations from their providers.
    /// </summary>
    public async Task AutoRefreshAsync(
        int fallbackHours,
        bool initial,
        ServerOffers offers,
        IReadOnlyList<(string Config, string? Text)> targets,
        Func<string, Task> offerChanged,
        Func<SubscriptionOutcome, Task> applied,
        CancellationToken ct)
    {
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        if (initial)
        {
            await offers.ApplySubscriptionsAsync(library, ct).ConfigureAwait(false);
        }

        var due = subscriptions.Where(one => initial || Due(one, fallbackHours, DateTimeOffset.UtcNow))
            .Select(one => one.Name).ToHashSet(StringComparer.Ordinal);
        var bindings = members.Where(one => one.Present)
            .ToLookup(one => one.ConfigName, StringComparer.Ordinal);
        var wanted = targets.Where(one => bindings[one.Config].Any(member => due.Contains(member.Subscription))
            || initial && !bindings.Contains(one.Config));
        await RefreshSelectedAsync(offers, wanted, subscription => initial || due.Contains(subscription.Name),
            offerChanged, applied, ct).ConfigureAwait(false);
    }

    private async Task RefreshSelectedAsync(
        ServerOffers offers,
        IEnumerable<(string Config, string? Text)> targets,
        Func<Subscription, bool> selected,
        Func<string, Task> offerChanged,
        Func<SubscriptionOutcome, Task> applied,
        CancellationToken ct)
    {
        var started = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using (var hello = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            hello.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await offers.AskEachAsync(targets, offerChanged, hello.Token).WaitAsync(hello.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        ct.ThrowIfCancellationRequested();

        var refresher = Refresher();
        foreach (var subscription in await store.ListSubscriptionsAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (selected(subscription))
            {
                var result = await refresher.AutoRefreshAsync(subscription.Name, started, ct).ConfigureAwait(false);
                var reason = Failure(result.Error);
                var ack = new IpcAck(result.Ok, reason);
                var outcome = SubscriptionOutcome.From(ack, result, subscription.Name);
                await applied(outcome).ConfigureAwait(false);
            }
        }
    }
    /// <summary>
    /// Watches the original subscription and its authorized replicas.
    /// </summary>
    public async Task<DateTimeOffset?> WatchLinkedChangesAsync(
        Func<CancellationToken, Task<bool>> enabled,
        Func<SubscriptionOutcome, Task> applied,
        CancellationToken ct,
        CancellationToken changed = default,
        ServerOffers? offers = null)
    {
        var refresher = Refresher();
        if (offers is not null && await enabled(ct).ConfigureAwait(false))
        {
            var pending = offers.TakeSubscriptionUpdates();
            if (pending.Count > 0)
            {
                var current = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
                foreach (var subscription in current)
                {
                    if (!pending.TryGetValue(subscription.Name, out var revision))
                    {
                        continue;
                    }

                    var personal = subscription.Personal;
                    if (revision is not null && revision == subscription.Revision
                        && (personal is null || !personal.Retry && personal.AppliedVersion == personal.Version))
                    {
                        continue;
                    }

                    var result = await refresher.RefreshAsync(subscription, ct).ConfigureAwait(false);
                    await Changed(result, subscription.Name).ConfigureAwait(false);
                }
            }
        }

        return await refresher.WatchLinkedChangesAsync(enabled, Changed, ct, changed).ConfigureAwait(false);

        Task Changed(SubscriptionResult result, string name)
        {
            var reason = Failure(result.Error);
            var ack = new IpcAck(result.Ok, reason);
            var outcome = SubscriptionOutcome.From(ack, result, name);
            return applied(outcome);
        }
    }

    private static string Failure(string error) => SubscriptionEntry.ErrorMessage(error);

    private static bool Belongs(SubscriptionMember member, string subscription)
    {
        return string.Equals(member.Subscription, subscription, StringComparison.Ordinal);
    }

    private SubscriptionRefresher Refresher()
    {
        return new SubscriptionRefresher(http, store, library)
        {
            PersonalXrayEnabled = XrayImportEnabled,
            Offers = Offers,
        };
    }
}
