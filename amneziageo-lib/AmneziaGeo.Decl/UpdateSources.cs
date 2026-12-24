using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace AmneziaGeo.Decl;

/// <summary>
/// The channels the releases of the client come in.
/// </summary>
public static class UpdateChannels
{
    /// <summary>
    /// Stable releases only.
    /// </summary>
    public const string Stable = "stable";

    /// <summary>
    /// Stable releases and betas.
    /// </summary>
    public const string Beta = "beta";

    /// <summary>
    /// Every release, the test builds too.
    /// </summary>
    public const string Test = "test";

    /// <summary>
    /// The channels in the order they widen.
    /// </summary>
    public static IReadOnlyList<string> All { get; } = [Stable, Beta, Test];

    /// <summary>
    /// The channel a word names; the fallback for any other word.
    /// </summary>
    public static string Of(string? word, string fallback) => word?.Trim().ToLowerInvariant() switch
    {
        Stable => Stable,
        Beta => Beta,
        Test => Test,
        _ => fallback,
    };

    /// <summary>
    /// The channel the switch of the prereleases stands for.
    /// </summary>
    public static string Of(bool prerelease) => prerelease ? Beta : Stable;

    /// <summary>
    /// Whether a channel takes prereleases.
    /// </summary>
    public static bool Prerelease(string channel) => channel is Beta or Test;

    /// <summary>
    /// The place of a channel in the order they widen; any other word stands with the stable releases.
    /// </summary>
    public static int Rank(string channel) => channel switch
    {
        Beta => 1,
        Test => 2,
        _ => 0,
    };

    /// <summary>
    /// Whether a channel takes the releases of another.
    /// </summary>
    public static bool Takes(string channel, string release) => Rank(release) <= Rank(channel);

    /// <summary>
    /// The channels a build offers to pick: a stable release and a beta leave the test channel out unless the device
    /// reads it.
    /// </summary>
    /// <param name="kind">The kind of the build: stable, beta or test; empty for a build of no kind.</param>
    /// <param name="picked">The channel the device reads.</param>
    /// <param name="testAvailable">Whether the device keeps the test channel.</param>
    public static IReadOnlyList<string> Offered(string kind, string picked, bool testAvailable = false) =>
        kind is Stable or Beta && !TestAvailable(kind, picked, testAvailable) ? [Stable, Beta] : All;

    public static bool TestAvailable(string kind, string picked, bool kept) =>
        kept || kind == Test || picked == Test;

    /// <summary>
    /// The channel a release tag goes out on: a test suffix (v1.2.3.4-test.1) on the test channel, any other suffix or
    /// a release marked prerelease on the betas.
    /// </summary>
    public static string OfTag(string? tag, bool prerelease)
    {
        var text = tag ?? string.Empty;
        var suffix = text.IndexOf('-', StringComparison.Ordinal);
        if (suffix < 0)
        {
            return prerelease ? Beta : Stable;
        }

        return text[(suffix + 1)..].StartsWith(Test, StringComparison.OrdinalIgnoreCase) ? Test : Beta;
    }
}

/// <summary>
/// A server that hands out the releases of the client, as the server of a config names it.
/// </summary>
/// <param name="Url">The address the manifests of the channels lie under.</param>
/// <param name="Pin">The SHA-256 of the certificate the address answers under, empty when it names none.</param>
/// <param name="Default">Whether the server asks to be taken for the updates while the device has picked none.</param>
/// <param name="Config">The config whose server names it.</param>
public sealed record UpdateServer(string Url, string Pin, bool Default, string Config);

/// <summary>
/// Where the installed copy of the client came from.
/// </summary>
/// <param name="Url">The address of the server it came from; empty for the address baked into the build.</param>
/// <param name="Pin">The SHA-256 of the certificate the server answered under.</param>
/// <param name="Version">The version it brought.</param>
public sealed record UpdateOrigin(string Url, string Pin, string Version)
{
    /// <summary>
    /// The address baked into the build.
    /// </summary>
    public static UpdateOrigin Baked { get; } = new(string.Empty, string.Empty, string.Empty);

    /// <summary>
    /// Whether it is a server of ours rather than the releases of the project.
    /// </summary>
    public bool Server => Url.Length > 0;

    /// <summary>
    /// Writes it for the store.
    /// </summary>
    public string Write() => JsonSerializer.Serialize(new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["url"] = Url,
        ["pin"] = Pin,
        ["version"] = Version,
    });

    /// <summary>
    /// Reads it back from the store; null when nothing readable is kept.
    /// </summary>
    public static UpdateOrigin? Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var url = Text(root, "url");

            return new UpdateOrigin(url.Length == 0 ? string.Empty : UpdateSources.Base(url) ?? string.Empty, Text(root, "pin"), Text(root, "version"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}

/// <summary>
/// One source the list of the update sources shows.
/// </summary>
/// <param name="Key">What picks it: origin for the source the installed copy came from, the address of a server otherwise.</param>
/// <param name="Host">The host it answers at, GitHub for the releases of the project.</param>
/// <param name="Config">The config whose server names it, empty for the releases of the project.</param>
/// <param name="Recommended">Whether its server asks to be taken for the updates.</param>
/// <param name="Address">The address its releases lie under, as the list shows it.</param>
public sealed record UpdateSourceEntry(string Key, string Host, string Config, bool Recommended, string Address = "");

/// <summary>
/// The source a check reads.
/// </summary>
/// <param name="Key">The entry of the list it stands for.</param>
/// <param name="Url">The address of the server, or the manifest baked into the build.</param>
/// <param name="Pin">The SHA-256 of the certificate the server answers under, empty where the machine proves it.</param>
/// <param name="Server">Whether it is a server of ours rather than the releases of the project.</param>
/// <param name="Origin">Whether the installed copy came from it, so the patches of its releases fit.</param>
/// <param name="Gone">The host of the server picked by hand that hands out no updates any more, empty while it does.</param>
public sealed record UpdateRoute(string Key, string Url, string Pin, bool Server, bool Origin, string Gone)
{
    /// <summary>
    /// The host it answers at.
    /// </summary>
    public string Host => UpdateSources.HostOf(Url);

    /// <summary>
    /// The address of the manifest of a channel.
    /// </summary>
    public string Manifest(string channel) => Server && Key != UpdateChannels.Test ? Url + channel + "/update.json" : Url;

    /// <summary>
    /// What the device records as its origin when it hands the setup to the installer; test keeps its regular origin.
    /// </summary>
    public UpdateOrigin? Handed(string version) => Key switch
    {
        UpdateChannels.Test => null,
        _ when Server => new UpdateOrigin(Url, Pin, version),
        _ => UpdateOrigin.Baked with { Version = version },
    };
}

/// <summary>
/// The release a check found and the address its files lie under.
/// </summary>
/// <param name="Manifest">The manifest of the release.</param>
/// <param name="BaseUrl">The address of the manifest; the files lie beside it.</param>
public sealed record UpdateRelease(UpdateManifest Manifest, Uri BaseUrl);

/// <summary>
/// Describes the outcome of checking update sources.
/// </summary>
public sealed record UpdateAttempt<T>(UpdateRoute Route, T? Offer, bool Succeeded, Exception? Error) where T : class;

/// <summary>
/// The failure of the last search for updates at a server, and when it began.
/// </summary>
/// <param name="Text">What went wrong, empty while the search goes through.</param>
/// <param name="Since">When it began, in milliseconds of the Unix time; 0 while nothing is wrong.</param>
public sealed record UpdateFault(string Text, long Since)
{
    /// <summary>
    /// Nothing wrong.
    /// </summary>
    public static UpdateFault None { get; } = new(string.Empty, 0);

    internal UpdateRoute? Route { get; init; }
    internal string Channel { get; init; } = string.Empty;

    /// <summary>
    /// Returns the fault of the given release source.
    /// </summary>
    public UpdateFault For(UpdateRoute route, string channel) => Route == route && Channel == channel ? this : None;
}

/// <summary>
/// Queues the latest check after a source selection.
/// </summary>
public sealed class UpdateCheckQueue
{
    private readonly SemaphoreSlim _checks = new(1, 1);
    private long _request;

    /// <summary>
    /// Records a requested source check.
    /// </summary>
    public long Request() => Interlocked.Increment(ref _request);

    /// <summary>
    /// Runs a check, waiting for the active check when it follows a source selection.
    /// </summary>
    public async Task<T?> RunAsync<T>(
        long request,
        Func<Task<T>> check,
        CancellationToken ct,
        bool wait = false) where T : class
    {
        var timeout = request == 0 && !wait ? 0 : Timeout.Infinite;
        if (!await _checks.WaitAsync(timeout, ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            return request == 0 || request == Volatile.Read(ref _request)
                ? await check().ConfigureAwait(false)
                : null;
        }
        finally
        {
            _checks.Release();
        }
    }
}

/// <summary>
/// Where the device takes the releases of the client from: the source its installed copy came from, or one of the
/// servers of its configs.
/// </summary>
public static class UpdateSources
{
    /// <summary>
    /// The key of the source the installed copy came from.
    /// </summary>
    public const string OriginKey = "origin";

    /// <summary>
    /// The word that leaves the pick to the servers.
    /// </summary>
    public const string AutoWord = "auto";

    /// <summary>
    /// The setting the origin is kept under.
    /// </summary>
    public const string OriginSetting = "update-origin";

    /// <summary>
    /// The setting the source handed the last setup to the installer is kept under.
    /// </summary>
    public const string HandedSetting = "update-origin-next";

    /// <summary>
    /// The text of a server that does not answer.
    /// </summary>
    public const string UnreachableKey = "Agent_UpdateSourceUnreachable";

    /// <summary>
    /// The text of a server that holds no release of the channel.
    /// </summary>
    public const string NoReleaseKey = "Agent_UpdateSourceNoRelease";

    /// <summary>
    /// The text of a server whose certificate is not the one its config names.
    /// </summary>
    public const string CertificateKey = "Agent_UpdateSourceCertificate";

    /// <summary>
    /// The text of a server picked by hand that hands out no updates any more.
    /// </summary>
    public const string GoneKey = "Agent_UpdateSourceGone";

    private const string ProjectHost = "GitHub";
    private const string UserAgent = "AmneziaGeo-UpdateChecker";

    private static readonly ConcurrentDictionary<string, HttpClient> _pinned = new(StringComparer.Ordinal);

    /// <summary>
    /// The address the releases of a server lie under, ending in a slash; null when the text is no such address.
    /// </summary>
    public static string? Base(string? text)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp)
            || address.Query.Length > 0
            || address.Fragment.Length > 0
            || address.UserInfo.Length > 0)
        {
            return null;
        }

        var url = address.GetLeftPart(UriPartial.Path);

        return url.EndsWith('/') ? url : url + "/";
    }

    /// <summary>
    /// The pick a word names: empty for none, origin, or the address of a server; null when the word names none of
    /// them.
    /// </summary>
    public static string? Choice(string? word)
    {
        var text = word?.Trim() ?? string.Empty;
        if (text.Length == 0 || string.Equals(text, AutoWord, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return string.Equals(text, OriginKey, StringComparison.OrdinalIgnoreCase) ? OriginKey : Base(text);
    }

    /// <summary>
    /// The servers that hand out updates, one per address, in the order of the configs that name them.
    /// </summary>
    public static IReadOnlyList<UpdateServer> Servers(IEnumerable<(string Config, ServerOffer Offer)> offers)
    {
        ArgumentNullException.ThrowIfNull(offers);

        return Servers(offers.Select(item => (item.Config, item.Offer, default(string))));
    }

    /// <summary>
    /// Lists the update servers of the configurations.
    /// </summary>
    public static IReadOnlyList<UpdateServer> Servers(IEnumerable<(string Config, ServerOffer Offer, string? Text)> offers)
    {
        ArgumentNullException.ThrowIfNull(offers);

        var servers = new List<UpdateServer>();
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (config, offer, text) in offers)
        {
            var feeds = offer.Ours ? offer.UpdateFeeds() : ServerOffer.UpdateFeedsFromConfig(text);
            foreach (var updates in feeds)
            {
                if (!indices.TryGetValue(updates.Url, out var index))
                {
                    indices.Add(updates.Url, servers.Count);
                    servers.Add(new UpdateServer(updates.Url, updates.Pin, updates.Default, config));
                }
                else if (updates.Default && !servers[index].Default)
                {
                    servers[index] = servers[index] with { Default = true };
                }
            }
        }

        return servers;
    }

    /// <summary>
    /// The origin once the version running is known: the source that handed a setup to the installer becomes the
    /// origin when the version it brought, or a later one, runs.
    /// </summary>
    public static (UpdateOrigin Origin, UpdateOrigin? Handed) Settle(UpdateOrigin origin, UpdateOrigin? handed, string running)
    {
        ArgumentNullException.ThrowIfNull(origin);

        if (handed is null)
        {
            return (origin, null);
        }

        return Version.TryParse(handed.Version, out var brought)
            && Version.TryParse(running, out var held)
            && held.CompareTo(brought) >= 0
                ? (handed, null)
                : (origin, handed);
    }

    /// <summary>
    /// The source a check reads: the server picked by hand, else the first server that asks to be taken, else the
    /// origin. A server picked by hand that hands out no updates any more gives way to the origin.
    /// </summary>
    public static UpdateRoute Pick(string baked, UpdateOrigin origin, string choice, IReadOnlyList<UpdateServer> servers)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(servers);

        var home = Home(baked, origin, servers);
        if (choice.Length == 0)
        {
            var offered = servers.FirstOrDefault(server => server.Default);

            return offered is null || (home.Server && Same(offered.Url, home.Url)) ? home : Route(offered, origin);
        }

        if (choice == OriginKey)
        {
            return home;
        }

        var picked = servers.FirstOrDefault(server => Same(server.Url, choice));
        if (picked is null)
        {
            return home with { Gone = HostOf(choice) };
        }

        return home.Server && Same(picked.Url, home.Url) ? home : Route(picked, origin);
    }

    /// <summary>
    /// The sources the list shows: the origin first, then every other server.
    /// </summary>
    public static IReadOnlyList<UpdateSourceEntry> Entries(string baked, UpdateOrigin origin, IReadOnlyList<UpdateServer> servers)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(servers);

        var home = origin.Server ? servers.FirstOrDefault(server => Same(server.Url, origin.Url)) : null;
        var entries = new List<UpdateSourceEntry>
        {
            home is null
                ? new UpdateSourceEntry(OriginKey, HostOf(baked), string.Empty, false, AddressOf(baked))
                : new UpdateSourceEntry(OriginKey, HostOf(home.Url), home.Config, home.Default, AddressOf(home.Url)),
        };

        entries.AddRange(servers
            .Where(server => !ReferenceEquals(server, home))
            .Select(server => new UpdateSourceEntry(server.Url, HostOf(server.Url), server.Config, server.Default, AddressOf(server.Url))));

        return entries;
    }

    /// <summary>
    /// Lists the update routes in source order.
    /// </summary>
    public static IReadOnlyList<UpdateRoute> Candidates(
        string baked, UpdateOrigin origin, IReadOnlyList<UpdateServer> servers, string channel, string testUrl)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(servers);

        if (channel == UpdateChannels.Test)
        {
            return [TestUpdateFeed.Route(testUrl)];
        }

        var home = Home(baked, origin, servers);
        var routes = new List<UpdateRoute> { home };
        var seen = new HashSet<string>(StringComparer.Ordinal) { home.Url };
        foreach (var server in servers)
        {
            if (seen.Add(server.Url))
            {
                routes.Add(Route(server, origin));
            }
        }

        return routes;
    }

    /// <summary>
    /// Selects the newest compatible update.
    /// </summary>
    public static async Task<UpdateAttempt<T>> CheckAvailableAsync<T>(
        IReadOnlyList<UpdateRoute> routes,
        string channel,
        Func<UpdateRoute, CancellationToken, Task<T?>> check,
        Func<T, string> version,
        Action<UpdateRoute, Exception?> onFailure,
        CancellationToken ct) where T : class
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(onFailure);

        var firstFailure = default(UpdateAttempt<T>);
        var firstAnswer = default(UpdateAttempt<T>);
        var newest = default(UpdateAttempt<T>);
        var newestVersion = default(Version);
        var attemptTimeout = TimeSpan.FromSeconds(12);
        foreach (var candidate in routes)
        {
            ct.ThrowIfCancellationRequested();

            var route = candidate;
            if (candidate.Gone.Length > 0)
            {
                onFailure(candidate, null);
                firstFailure ??= new UpdateAttempt<T>(candidate, null, false, null);
                route = candidate with { Gone = string.Empty };
            }

            var offer = default(T);
            var error = default(Exception);
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(attemptTimeout);
                offer = await check(route, attempt.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                error = ex;
            }

            ct.ThrowIfCancellationRequested();
            if (FaultKey(route, offer is not null, error).Length == 0)
            {
                firstAnswer ??= new UpdateAttempt<T>(route, null, true, null);
                if (offer is not null
                    && Version.TryParse(version(offer), out var offeredVersion)
                    && (newestVersion is null || offeredVersion > newestVersion))
                {
                    newest = new UpdateAttempt<T>(route, offer, true, null);
                    newestVersion = offeredVersion;
                }

                continue;
            }

            onFailure(route, error);
            firstFailure ??= new UpdateAttempt<T>(route, null, false, error);
        }

        return newest ?? firstAnswer ?? firstFailure ?? throw new ArgumentException("At least one update source is required.", nameof(routes));
    }

    /// <summary>
    /// The host an address answers at, GitHub for the releases of the project.
    /// </summary>
    public static string HostOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address))
        {
            return url;
        }

        if (string.Equals(address.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || address.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase))
        {
            return ProjectHost;
        }

        return address.IsDefaultPort ? address.Host : address.Authority;
    }

    /// <summary>
    /// The address the releases lie under as the list shows it: the releases of the repository at GitHub, the address
    /// of a server without its scheme.
    /// </summary>
    public static string AddressOf(string url)
    {
        if (UpdateFeed.TryGitHubRepo(url, out var owner, out var repo))
        {
            return $"github.com/{owner}/{repo}/releases";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var address))
        {
            return url;
        }

        var host = address.IsDefaultPort ? address.Host : address.Authority;

        return host + address.AbsolutePath.TrimEnd('/');
    }

    /// <summary>
    /// The client that reads a server under the certificate pinned besides the ones the machine proves; null where
    /// nothing is pinned.
    /// </summary>
    public static HttpClient? Pinned(string pin)
    {
        if (string.IsNullOrEmpty(pin))
        {
            return null;
        }

        return _pinned.GetOrAdd(pin, key =>
        {
            var handler = new SocketsHttpHandler();
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                errors == SslPolicyErrors.None
                || (certificate is not null
                    && string.Equals(Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData())), key, StringComparison.OrdinalIgnoreCase));

            return new HttpClient(handler);
        });
    }

    /// <summary>
    /// Reads the test feed, the channel manifest at a server, or the releases of the project.
    /// </summary>
    /// <param name="http">The client of the releases of the project.</param>
    /// <param name="route">The source.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="reading">Told every address read, for the row of a failure.</param>
    /// <param name="ct">Cancels the reading.</param>
    public static async Task<UpdateRelease?> FetchAsync(HttpClient http, UpdateRoute route, string channel, Action<string> reading, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(reading);

        if (channel == UpdateChannels.Test)
        {
            var index = route.Key == UpdateChannels.Test ? route.Url : TestUpdateFeed.Route().Url;
            return await TestUpdateFeed.ReadAsync(index, reading, ct).ConfigureAwait(false);
        }

        if (route.Key == UpdateChannels.Test)
        {
            return null;
        }

        if (route.Server)
        {
            var address = route.Manifest(channel);
            reading(address);
            var json = await (Pinned(route.Pin) ?? http).GetStringAsync(address, ct).ConfigureAwait(false);

            return UpdateFeed.ParseManifest(json) is { } manifest ? new UpdateRelease(manifest, new Uri(address)) : null;
        }

        if (UpdateChannels.Prerelease(channel) && UpdateFeed.TryGitHubRepo(route.Url, out var owner, out var repo))
        {
            var releases = UpdateFeed.ReleasesUrl(owner, repo);
            reading(releases);
            using var request = new HttpRequestMessage(HttpMethod.Get, releases);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode
                && UpdateFeed.SelectManifestUrl(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), channel) is { } picked)
            {
                reading(picked);
                if (UpdateFeed.ParseManifest(await http.GetStringAsync(picked, ct).ConfigureAwait(false)) is { } prerelease)
                {
                    return new UpdateRelease(prerelease, new Uri(picked));
                }
            }
        }

        reading(route.Url);
        var stable = await http.GetStringAsync(route.Url, ct).ConfigureAwait(false);

        return UpdateFeed.ParseManifest(stable) is { } found ? new UpdateRelease(found, new Uri(route.Url)) : null;
    }

    /// <summary>
    /// The published file of a release as the device may take it from a source: the patch beside it only from the
    /// source the installed copy came from.
    /// </summary>
    public static UpdateAsset? Fitting(UpdateAsset? asset, UpdateRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);

        return asset is { Patch: not null } && !route.Origin ? asset with { Patch = null } : asset;
    }

    /// <summary>
    /// The text key of what kept a check of a source from a release: the server picked by hand gone, the failure of
    /// the reading at a server, nothing for a check that went through.
    /// </summary>
    /// <param name="route">The source checked.</param>
    /// <param name="found">Whether a release was read.</param>
    /// <param name="error">What the reading threw, null when it threw nothing.</param>
    public static string FaultKey(UpdateRoute route, bool found, Exception? error)
    {
        ArgumentNullException.ThrowIfNull(route);

        if (route.Gone.Length > 0)
        {
            return GoneKey;
        }

        if (error is null && (found || !route.Server || route.Key == UpdateChannels.Test))
        {
            return string.Empty;
        }

        return error switch
        {
            null or JsonException => NoReleaseKey,
            HttpRequestException { StatusCode: HttpStatusCode.NotFound } => NoReleaseKey,
            HttpRequestException { InnerException: AuthenticationException } => CertificateKey,
            _ => UnreachableKey,
        };
    }

    /// <summary>
    /// The fault after a check: the one held while the text stays the same, a new one from now when it changes.
    /// </summary>
    public static UpdateFault Next(UpdateFault held, string text, DateTimeOffset now, UpdateRoute? route = null, string channel = "")
    {
        ArgumentNullException.ThrowIfNull(held);

        if (held.Route == route && held.Channel == channel && string.Equals(held.Text, text, StringComparison.Ordinal))
        {
            return held;
        }

        return text.Length == 0 ? UpdateFault.None : new UpdateFault(text, now.ToUnixTimeMilliseconds()) { Route = route, Channel = channel };
    }

    // Addresses of the same server; the host goes in any case.
    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.Ordinal);

    // The source the installed copy came from: its server while a config still names it, the baked address otherwise.
    private static UpdateRoute Home(string baked, UpdateOrigin origin, IReadOnlyList<UpdateServer> servers)
    {
        if (origin.Server && servers.FirstOrDefault(server => Same(server.Url, origin.Url)) is { } server)
        {
            return new UpdateRoute(OriginKey, server.Url, server.Pin, true, true, string.Empty);
        }

        return new UpdateRoute(OriginKey, baked, string.Empty, false, !origin.Server, string.Empty);
    }

    private static UpdateRoute Route(UpdateServer server, UpdateOrigin origin) =>
        new(server.Url, server.Url, server.Pin, true, origin.Server && Same(origin.Url, server.Url), string.Empty);
}
