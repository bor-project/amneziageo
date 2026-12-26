using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

/// <summary>
/// Что подписка получила за одно чтение.
/// </summary>
public sealed record SubscriptionSnapshot(
    IReadOnlyList<VpnLinkCodec.Imported> Configs,
    string Title,
    int IntervalHours,
    SubscriptionCodec.Usage? Usage,
    string Revision = "",
    bool Marked = false);

/// <summary>
/// Итог обновления одной подписки.
/// </summary>
public sealed record SubscriptionResult(int Added, int Updated, int Gone, IReadOnlyList<string> Rewritten, string Error = "")
{
    /// <summary>
    /// Прошло ли обновление без ошибки.
    /// </summary>
    public bool Ok => Error.Length == 0;

    /// <summary>
    /// Конфигурации, которые подписка сняла.
    /// </summary>
    public IReadOnlyList<string> Dropped { get; init; } = [];

    /// <summary>
    /// Ответ пришёл не от панели AmneziaGeo.
    /// </summary>
    public bool Foreign { get; init; }
}

/// <summary>
/// Библиотека конфигураций со стороны подписки: у каждой платформы своё хранилище, набор операций один.
/// </summary>
public interface ISubscriptionLibrary
{
    /// <summary>
    /// Имена всех заведённых конфигураций.
    /// </summary>
    Task<IReadOnlyCollection<string>> NamesAsync(CancellationToken ct);

    /// <summary>
    /// Текст конфигурации, либо null, если её нет.
    /// </summary>
    Task<string?> TextAsync(string name, CancellationToken ct);

    /// <summary>
    /// Заводит конфигурацию.
    /// </summary>
    Task AddAsync(string name, string confText, CancellationToken ct);

    /// <summary>
    /// Переписывает текст заведённой конфигурации.
    /// </summary>
    Task EditAsync(string name, string confText, CancellationToken ct);

    /// <summary>
    /// Снимает конфигурацию, оставляя настройки, заданные пользователем рядом с ней.
    /// </summary>
    Task DropAsync(string name, CancellationToken ct);

    /// <summary>
    /// Сносит конфигурацию со всем, что платформа держит рядом с ней.
    /// </summary>
    Task RemoveAsync(string name, CancellationToken ct);
}

/// <summary>
/// Читает подписку и приводит к ней библиотеку: новые узлы заводит, изменившиеся переписывает, пропавшие
/// снимает. Текст конфигурации меняется, имя и все настройки пользователя остаются на месте.
/// </summary>
public sealed partial class SubscriptionRefresher(GeoHttp http, IStateStore store, ISubscriptionLibrary library, TimeSpan? fetchTimeout = null)
{
    // Сколько ждать ответа панели.
    private readonly TimeSpan _fetchTimeout = fetchTimeout ?? TimeSpan.FromSeconds(25);

    /// <summary>
    /// Читает подписку по адресу и разбирает и тело, и заголовки. Сертификат с названным отпечатком тоже принимается.
    /// </summary>
    public async Task<SubscriptionSnapshot> FetchAsync(string url, string pin, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_fetchTimeout);
        try
        {
            return await ReadAsync(url, pin, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when ((ex is OperationCanceledException or HttpRequestException) && limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"no answer in {_fetchTimeout.TotalSeconds:0} seconds", ex);
        }
    }

    private async Task<SubscriptionSnapshot> FetchOriginAsync(Subscription subscription, CancellationToken ct)
    {
        var fetched = await FetchAsync(subscription.Url, subscription.Pin, ct).ConfigureAwait(false);
        var current = (await store.ListSubscriptionsAsync(ct).ConfigureAwait(false)).FirstOrDefault(one => one.Name == subscription.Name);
        if (current is not null && (current.Url != subscription.Url || current.Pin != subscription.Pin || current.Fault.Length > 0))
        {
            throw new InvalidOperationException("configuration-update-stale");
        }

        if (current is not null && !fetched.Marked && fetched.Configs.Any(item => !XrayLinkCodec.IsLink(item.ConfText)))
        {
            var members = await store.ListSubscriptionMembersAsync(current.Name, ct).ConfigureAwait(false);
            foreach (var member in members.Where(one => one.Present))
            {
                var text = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
                if (XrayLinkCodec.IsLink(text))
                {
                    throw new InvalidOperationException("configuration-update-invalid");
                }
            }
        }

        if (current is not null && fetched.Revision.Length > 0 && fetched.Revision == current.Revision)
        {
            foreach (var member in await store.ListSubscriptionMembersAsync(current.Name, ct).ConfigureAwait(false))
            {
                if (!member.Present)
                {
                    continue;
                }

                var text = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
                var kept = await ServerOfferStore.KeptAsync(store, member.ConfigName, text, ct).ConfigureAwait(false);
                if (kept is not null && kept.Asked == DateTimeOffset.UnixEpoch && kept.Offer.Features.ContainsKey(LinkedNodes.Access)
                    && !fetched.Configs.Any(item => SubscriptionMerge.SameText(text, item.ConfText)))
                {
                    throw new InvalidOperationException("configuration-update-stale");
                }
            }
        }

        return fetched;
    }

    // Читает подписку по адресу без предела ожидания.
    private async Task<SubscriptionSnapshot> ReadAsync(string url, string pin, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        using (request)
        {
            // На Accept: text/html панель отдаёт свою страницу вместо списка ссылок.
            request.Headers.TryAddWithoutValidation("Accept", "text/plain, */*");

            // Подписка везёт приватные ключи: чужой сертификат отвергаем, а не обходим.
            var response = await http.ReadSubscriptionAsync(request, pin, ct).ConfigureAwait(false);
            using (response)
            {
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null)
                {
                    throw new InvalidOperationException("incomplete subscription response");
                }

                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var revision = response.Headers.ETag?.Tag.Trim('"') ?? string.Empty;
                var marked = SubscriptionCodec.IsMarked(Header(response, SubscriptionCodec.MarkHeader));
                if (marked && revision.Length == 32 && revision.All(char.IsAsciiHexDigit)
                    && !revision.Equals(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..32],
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("configuration-update-stale");
                }

                if (LinkedProfileReader.IsPublic(body))
                {
                    throw new InvalidOperationException(NeedsOriginal);
                }

                return new SubscriptionSnapshot(
                    SubscriptionCodec.Parse(body),
                    SubscriptionCodec.ParseTitle(Header(response, "Profile-Title")) ?? string.Empty,
                    SubscriptionCodec.ParseUpdateInterval(Header(response, "Profile-Update-Interval")),
                    SubscriptionCodec.ParseUsage(Header(response, "Subscription-Userinfo")),
                    revision,
                    marked);
            }
        }
    }

    /// <summary>
    /// Обновляет одну подписку и запоминает, чем это кончилось.
    /// </summary>
    public Task<SubscriptionResult> RefreshAsync(Subscription subscription, CancellationToken ct)
    {
        // Подписку, которую сервер держит выключенной, не читаем: ответа не будет.
        if (subscription.Fault.Length > 0)
        {
            var reason = $"the server keeps the subscription off: {subscription.Fault} {subscription.FaultDetail}".TrimEnd();
            return Task.FromResult(new SubscriptionResult(0, 0, 0, [], reason));
        }

        return LockedAsync(() => MergeAsync(subscription, null, false, ct), ct);
    }

    /// <summary>
    /// Проверяет источник и импортирует конфигурации подписки.
    /// </summary>
    public Task<SubscriptionResult> FirstReadAsync(
        Subscription subscription,
        string? soleName,
        CancellationToken ct,
        bool allowXrayImport = true)
    {
        return LockedAsync(() => MergeAsync(subscription, soleName, true, ct, allowXrayImport), ct);
    }

    // Читает подписку и приводит к ней библиотеку.
    private async Task<SubscriptionResult> MergeAsync(
        Subscription subscription,
        string? soleName,
        bool first,
        CancellationToken ct,
        bool allowXrayImport = true)
    {
        var snapshot = default(SubscriptionSnapshot);
        try
        {
            snapshot = await FetchOriginAsync(subscription, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or UriFormatException or InvalidOperationException)
        {
            if (Offline(ex))
            {
                ct.ThrowIfCancellationRequested();
                if (first)
                {
                    return NeedOriginal();
                }

                if (await PublicAsync(subscription, ct).ConfigureAwait(false) is { } fallback)
                {
                    return fallback;
                }
            }

            var reason = Reason(ex, subscription.Url);
            var held = (await store.ListSubscriptionsAsync(ct).ConfigureAwait(false)).FirstOrDefault(one => one.Name == subscription.Name);
            if (held is not null && (held.Url != subscription.Url || held.Pin != subscription.Pin || held.Fault.Length > 0))
            {
                return Stale();
            }

            await store.SaveSubscriptionAsync(
                (held ?? subscription) with { CheckedAt = DateTimeOffset.UtcNow, LastError = reason },
                ct).ConfigureAwait(false);
            return new SubscriptionResult(0, 0, 0, [], reason);
        }

        if (first && !allowXrayImport && snapshot.Configs.Any(item => XrayLinkCodec.IsLink(item.ConfText)))
        {
            return new SubscriptionResult(0, 0, 0, [], XrayLinkCodec.ImportUnavailableMessageKey);
        }

        if (first && !snapshot.Marked && (snapshot.Configs.Count == 0
            || !snapshot.Configs.All(item => XrayLinkCodec.TryRead(item.ConfText, out _))))
        {
            return new SubscriptionResult(0, 0, 0, [], "the answer is not from an AmneziaGeo panel") { Foreign = true };
        }

        var members = await store.ListSubscriptionMembersAsync(subscription.Name, ct).ConfigureAwait(false);

        // Тело без узлов при уже заведённых конфигурациях - мусор вместо подписки: каталог не трогаем.
        if (snapshot.Configs.Count == 0 && (first || members.Count > 0))
        {
            var reason = "the subscription holds no nodes";
            await store.SaveSubscriptionAsync(
                subscription with { CheckedAt = DateTimeOffset.UtcNow, LastError = reason },
                ct).ConfigureAwait(false);
            return new SubscriptionResult(0, 0, 0, [], reason);
        }

        var names = await library.NamesAsync(ct).ConfigureAwait(false);
        var texts = await TextsAsync(members, names, ct).ConfigureAwait(false);
        var plan = SubscriptionMerge.Plan(snapshot.Configs, members, names, texts, soleName);

        var added = 0;
        var rewritten = new List<string>();
        var dropped = new List<string>();
        foreach (var change in plan)
        {
            switch (change.Kind)
            {
                case SubscriptionChangeKind.Add:
                    await library.AddAsync(change.ConfigName, change.ConfText, ct).ConfigureAwait(false);
                    await store.SaveSubscriptionMemberAsync(
                        new SubscriptionMember(subscription.Name, change.Remark, change.ConfigName),
                        ct).ConfigureAwait(false);
                    added++;
                    break;
                case SubscriptionChangeKind.Update:
                    // Текст переписывается только когда он и правда другой: иначе перезапуск туннеля был бы зря.
                    var current = texts.GetValueOrDefault(change.ConfigName);
                    if (!SubscriptionMerge.SameText(current, change.ConfText))
                    {
                        await library.EditAsync(change.ConfigName, change.ConfText, ct).ConfigureAwait(false);
                        rewritten.Add(change.ConfigName);
                    }

                    await ConfigurationUpdates.ClearAsync(store, change.ConfigName, ct).ConfigureAwait(false);

                    // Переименованный узел переезжает на новое имя, а не заводится вторым.
                    if (change.PreviousRemark.Length > 0
                        && !string.Equals(change.PreviousRemark, change.Remark, StringComparison.Ordinal))
                    {
                        await store.RemoveSubscriptionMemberAsync(subscription.Name, change.PreviousRemark, ct).ConfigureAwait(false);
                    }

                    await store.SaveSubscriptionMemberAsync(
                        new SubscriptionMember(subscription.Name, change.Remark, change.ConfigName),
                        ct).ConfigureAwait(false);
                    break;
                default:
                    // Узла в подписке больше нет - конфигурация уходит, её настройки ждут возврата узла.
                    if (names.Contains(change.ConfigName, StringComparer.Ordinal))
                    {
                        await library.DropAsync(change.ConfigName, ct).ConfigureAwait(false);
                        dropped.Add(change.ConfigName);
                    }

                    await ConfigurationUpdates.ClearAsync(store, change.ConfigName, ct).ConfigureAwait(false);
                    await store.SaveSubscriptionMemberAsync(
                        new SubscriptionMember(subscription.Name, change.Remark, change.ConfigName, false),
                        ct).ConfigureAwait(false);
                    break;
            }
        }

        await store.SaveSubscriptionAsync(
            subscription with
            {
                Title = snapshot.Title.Length > 0 ? snapshot.Title : subscription.Title,
                IntervalHours = snapshot.IntervalHours > 0 ? snapshot.IntervalHours : subscription.IntervalHours,
                Upload = snapshot.Usage?.Upload ?? subscription.Upload,
                Download = snapshot.Usage?.Download ?? subscription.Download,
                Total = snapshot.Usage?.Total ?? subscription.Total,
                Expires = snapshot.Usage?.Expires ?? subscription.Expires,
                CheckedAt = DateTimeOffset.UtcNow,
                LastError = string.Empty,
                Revision = snapshot.Revision,
                Offered = snapshot.Revision.Length > 0 ? snapshot.Revision : subscription.Offered,
            },
            ct).ConfigureAwait(false);

        return new SubscriptionResult(added, rewritten.Count, dropped.Count, rewritten) { Dropped = dropped };
    }

    // Тексты заведённых конфигураций подписки: по ним узнаётся узел, которому сменили имя.
    private async Task<Dictionary<string, string>> TextsAsync(
        IReadOnlyList<SubscriptionMember> members,
        IReadOnlyCollection<string> names,
        CancellationToken ct)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (texts.ContainsKey(member.ConfigName) || !names.Contains(member.ConfigName, StringComparer.Ordinal))
            {
                continue;
            }

            if (await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false) is { } text)
            {
                texts[member.ConfigName] = text;
            }
        }

        return texts;
    }

    // Почему подписка не прочитана, словами для её строки.
    private static string Reason(Exception ex, string url)
    {
        if (ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } && Offline(ex))
        {
            return SubscriptionEntry.ConnectionInterrupted;
        }

        return SubscriptionTls.Message(ex, url) ?? ex.Message;
    }

    private static string? Header(HttpResponseMessage response, string name)
    {
        return response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }
}
