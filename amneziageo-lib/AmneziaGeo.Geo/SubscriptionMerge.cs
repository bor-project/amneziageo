using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

/// <summary>
/// Что обновление подписки делает с одной конфигурацией.
/// </summary>
public enum SubscriptionChangeKind
{
    /// <summary>Узел появился в подписке впервые.</summary>
    Add,

    /// <summary>Узел уже заведён, у него сменился текст.</summary>
    Update,

    /// <summary>Узла в подписке больше нет.</summary>
    Gone,
}

/// <summary>
/// Одно решение по узлу подписки. PreviousRemark несёт прежнее имя узла, когда подписка его переименовала.
/// </summary>
public sealed record SubscriptionChange(
    string Remark,
    string ConfigName,
    string ConfText,
    SubscriptionChangeKind Kind,
    string PreviousRemark = "");

/// <summary>
/// Сводит прочитанную подписку с тем, что уже заведено: чистая функция без базы и сети.
/// </summary>
public static class SubscriptionMerge
{
    /// <summary>
    /// Возвращает решения по каждому узлу подписки и по каждому пропавшему из неё. Тексты заведённых
    /// конфигураций опознают узел, которому подписка сменила имя. Единственный узел первого чтения получает
    /// данное имя.
    /// </summary>
    public static IReadOnlyList<SubscriptionChange> Plan(
        IReadOnlyList<VpnLinkCodec.Imported> fetched,
        IReadOnlyList<SubscriptionMember> members,
        IReadOnlyCollection<string> configNames,
        IReadOnlyDictionary<string, string>? texts = null,
        string? soleName = null)
    {
        var known = new Dictionary<string, SubscriptionMember>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            known[member.Remark] = member;
        }

        var taken = new HashSet<string>(configNames, StringComparer.Ordinal);
        var byKey = ByKey(members, texts, fetched);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var plan = new List<SubscriptionChange>();
        var given = Given(fetched, members, soleName);

        foreach (var imported in fetched)
        {
            var remark = Remark(imported);
            if (!seen.Add(remark))
            {
                continue;
            }

            var member = Match(remark, imported.ConfText, known, byKey, taken, kept);
            if (member is not null)
            {
                kept.Add(member.ConfigName);
                plan.Add(new SubscriptionChange(
                    remark, member.ConfigName, imported.ConfText, SubscriptionChangeKind.Update, member.Remark));
                continue;
            }

            var name = Returned(remark, known, taken, kept) ?? Unique(given ?? NodeName(imported, fetched), taken);
            taken.Add(name);
            plan.Add(new SubscriptionChange(remark, name, imported.ConfText, SubscriptionChangeKind.Add));
        }

        foreach (var member in members)
        {
            if (!kept.Contains(member.ConfigName) && !seen.Contains(member.Remark))
            {
                plan.Add(new SubscriptionChange(member.Remark, member.ConfigName, string.Empty, SubscriptionChangeKind.Gone));
            }
        }

        return plan;
    }

    // Имя, данное при заведении, если первое чтение принесло один узел.
    private static string? Given(
        IReadOnlyList<VpnLinkCodec.Imported> fetched,
        IReadOnlyList<SubscriptionMember> members,
        string? soleName)
    {
        return !string.IsNullOrWhiteSpace(soleName)
            && members.Count == 0
            && fetched.Select(Remark).Distinct(StringComparer.Ordinal).Count() == 1
            ? soleName.Trim()
            : null;
    }

    // Имя конфигурации, снятой уходом узла из подписки: вернувшийся узел садится на него вместе с настройками.
    private static string? Returned(
        string remark,
        Dictionary<string, SubscriptionMember> known,
        HashSet<string> taken,
        HashSet<string> kept)
    {
        return known.TryGetValue(remark, out var member)
            && !member.Present
            && !taken.Contains(member.ConfigName)
            && !kept.Contains(member.ConfigName)
            ? member.ConfigName
            : null;
    }

    // Узел ищется по имени, а переименованный - по ключу клиента: его подписка не меняет ни от порта, ни от
    // адреса. Занятая этим же чтением конфигурация второму узлу не достаётся.
    private static SubscriptionMember? Match(
        string remark,
        string confText,
        Dictionary<string, SubscriptionMember> known,
        Dictionary<string, SubscriptionMember> byKey,
        HashSet<string> taken,
        HashSet<string> kept)
    {
        // Конфигурацию могли удалить руками - тогда узел заводится заново.
        if (known.TryGetValue(remark, out var member) && Free(member))
        {
            return member;
        }

        var key = ClientKey(confText);
        return key.Length > 0 && byKey.TryGetValue(key, out var renamed) && Free(renamed) ? renamed : null;

        bool Free(SubscriptionMember item)
        {
            return taken.Contains(item.ConfigName) && !kept.Contains(item.ConfigName);
        }
    }

    private static Dictionary<string, SubscriptionMember> ByKey(
        IReadOnlyList<SubscriptionMember> members,
        IReadOnlyDictionary<string, string>? texts,
        IReadOnlyList<VpnLinkCodec.Imported> fetched)
    {
        var map = new Dictionary<string, SubscriptionMember>(StringComparer.Ordinal);
        if (texts is null)
        {
            return map;
        }

        foreach (var member in members)
        {
            if (texts.TryGetValue(member.ConfigName, out var text) && ClientKey(text) is { Length: > 0 } key)
            {
                map.TryAdd(key, member);
            }
        }

        // Сопоставляет переехавший узел только при однозначном совпадении в обеих версиях подписки.
        var existing = new Dictionary<string, SubscriptionMember?>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (member.Present && texts.TryGetValue(member.ConfigName, out var text)
                && XrayLinkCodec.TryRead(text, out var endpoint))
            {
                var identity = XrayIdentity(endpoint);
                if (!existing.TryAdd(identity, member))
                {
                    existing[identity] = null;
                }
            }
        }

        if (existing.Count > 0)
        {
            var addresses = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var item in fetched)
            {
                if (XrayLinkCodec.TryRead(item.ConfText, out var endpoint))
                {
                    var identity = XrayIdentity(endpoint);
                    var current = ClientKey(item.ConfText);
                    if (!addresses.TryAdd(identity, current) && addresses[identity] != current)
                    {
                        addresses[identity] = null;
                    }
                }
            }

            foreach (var (identity, current) in addresses)
            {
                if (current is not null && existing.GetValueOrDefault(identity) is { } member)
                {
                    map.TryAdd(current, member);
                }
            }
        }

        return map;
    }

    internal static string PersonalIdentity(string text)
    {
        if (XrayLinkCodec.TryRead(text, out var endpoint))
        {
            var credential = XrayLinkCodec.Credential(endpoint);
            var identity = $"{endpoint.Scheme}:{credential}";
            return Digest(identity);
        }

        return KeyRemark(text);
    }

    private static string XrayIdentity(Uri endpoint)
    {
        var query = System.Web.HttpUtility.ParseQueryString(endpoint.Query);
        var type = query["type"]?.Trim().ToLowerInvariant();
        var id = XrayLinkCodec.Credential(endpoint) ?? string.Empty;
        if (endpoint.Scheme == "trojan")
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(id);
            id = SubscriptionCodec.Digest(bytes);
        }

        var key = $"{endpoint.Scheme}:{id}";
        return type is null or "" or "tcp" or "raw" ? key : $"{key}/{type}";
    }

    // Ключ клиента из [Interface]: он один на узел и переживает и переименование, и переезд сервера.
    private static string ClientKey(string confText)
    {
        if (XrayLinkCodec.TryRead(confText, out var endpoint))
        {
            var identity = XrayIdentity(endpoint);
            return $"{identity}@{endpoint.Authority}";
        }

        if (XrayJsonConfig.Read(confText) is { } profile)
        {
            var digest = profile.SubscriptionIdentity();
            return $"xray-json:{digest}";
        }

        foreach (var rawLine in confText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("[Peer]", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!line.StartsWith("PrivateKey", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var equals = line.IndexOf('=');
            if (equals > 0)
            {
                return line[(equals + 1)..].Trim();
            }
        }

        return string.Empty;
    }

    // Хвост чужого имени именем не считается: панель именует только первый узел подписки.
    private static string NodeName(VpnLinkCodec.Imported imported, IReadOnlyList<VpnLinkCodec.Imported> fetched)
    {
        var name = imported.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return VpnLinkCodec.HostName(imported.ConfText) ?? "config";
        }

        if (!BareTag(name, fetched))
        {
            return name;
        }

        var port = VpnLinkCodec.EndpointPort(imported.ConfText);
        return port > 0 ? $"{name}-{port}" : name;
    }

    private static bool BareTag(string name, IReadOnlyList<VpnLinkCodec.Imported> fetched)
    {
        foreach (var other in fetched)
        {
            var full = other.Name?.Trim();
            if (full is { Length: > 0 } && full.Length > name.Length
                && full.EndsWith("-" + name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Имя узла по ключу клиента из текста конфигурации; пустая строка, когда ключа в нём нет.
    /// </summary>
    public static string KeyRemark(string confText)
    {
        var key = ClientKey(confText);

        return key.Length > 0 ? "key:" + Digest(key) : string.Empty;
    }

    /// <summary>
    /// Сравнивает тексты конфигурации без учёта пустых строк, пробелов и регистра ключей.
    /// </summary>
    public static bool SameText(string? held, string fetched)
    {
        if (XrayClientProfile.IsConfig(fetched) || XrayClientProfile.IsConfig(held))
        {
            return string.Equals(held, fetched, StringComparison.Ordinal);
        }

        return held is not null && Lines(held).SequenceEqual(Lines(fetched), StringComparer.Ordinal);
    }

    internal static bool OnlyProxyOrderOrDefaultChanged(string before, string after)
    {
        var oldPayload = ConfigServices.ProxyList(before);
        var newPayload = ConfigServices.ProxyList(after);
        if (oldPayload.Length is 0 or > 1024 * 1024 || newPayload.Length is 0 or > 1024 * 1024 || oldPayload == newPayload)
        {
            return false;
        }

        var oldLines = Lines(before).Where(line => !ConfigServices.IsProxyListComment(line));
        var newLines = Lines(after).Where(line => !ConfigServices.IsProxyListComment(line));
        if (!oldLines.SequenceEqual(newLines, StringComparer.Ordinal))
        {
            return false;
        }

        try
        {
            var oldBytes = Convert.FromBase64String(oldPayload);
            var newBytes = Convert.FromBase64String(newPayload);
            using var oldCatalog = JsonDocument.Parse(oldBytes);
            using var newCatalog = JsonDocument.Parse(newBytes);
            var previous = oldCatalog.RootElement;
            var current = newCatalog.RootElement;
            if (previous.GetProperty("version").GetInt32() != 2 || current.GetProperty("version").GetInt32() != 2
                || !SameField("source") || !SameField("proof") || !SameField("automatic"))
            {
                return false;
            }

            var oldItems = previous.GetProperty("items");
            var newItems = current.GetProperty("items");
            if (oldItems.GetArrayLength() != newItems.GetArrayLength())
            {
                return false;
            }

            var oldOrder = oldItems.EnumerateArray().OrderBy(ProxyItemId, StringComparer.Ordinal);
            var newOrder = newItems.EnumerateArray().OrderBy(ProxyItemId, StringComparer.Ordinal);
            return oldOrder.Zip(newOrder, JsonElement.DeepEquals).All(equal => equal);

            bool SameField(string field)
            {
                var oldValue = previous.GetProperty(field);
                var newValue = current.GetProperty(field);
                return JsonElement.DeepEquals(oldValue, newValue);
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

    private static string? ProxyItemId(JsonElement item) => item.GetProperty("id").GetString();

    // Строки текста в одном виде: без пустых, с ключом в нижнем регистре и списком через запятую с пробелом.
    private static IEnumerable<string> Lines(string confText)
    {
        foreach (var rawLine in confText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var equals = line.IndexOf('=');
            if (line.StartsWith('['))
            {
                yield return line.ToLowerInvariant();
            }
            else if (line.StartsWith('#') || equals <= 0)
            {
                yield return line;
            }
            else
            {
                var values = line[(equals + 1)..].Split(',').Select(part => part.Trim());
                yield return line[..equals].Trim().ToLowerInvariant() + " = " + string.Join(", ", values);
            }
        }
    }

    // Узел опознаётся по ключу клиента: панель и переименовывает узлы, и раздаёт нескольким одно имя. Без
    // ключа остаётся имя, а без имени - пир и хост.
    private static string Remark(VpnLinkCodec.Imported imported)
    {
        if (KeyRemark(imported.ConfText) is { Length: > 0 } keyed)
        {
            return keyed;
        }

        if (!string.IsNullOrWhiteSpace(imported.Name))
        {
            return imported.Name!.Trim();
        }

        return $"{PublicKey(imported.ConfText)}@{VpnLinkCodec.HostName(imported.ConfText) ?? string.Empty}";
    }

    // Отпечаток ключа: в хранилище едет он, а не сам ключ.
    private static string Digest(string value)
    {
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..32];
    }

    private static string PublicKey(string confText)
    {
        foreach (var rawLine in confText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("PublicKey", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var equals = line.IndexOf('=');
            if (equals > 0)
            {
                return line[(equals + 1)..].Trim();
            }
        }

        return string.Empty;
    }

    // Суффикс через дефис: имя конфигурации становится именем адаптера, а скобки и пробел он не принимает.
    internal static string Unique(string baseName, IReadOnlySet<string> taken)
    {
        if (!taken.Contains(baseName))
        {
            return baseName;
        }

        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName}-{i}";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }
}
