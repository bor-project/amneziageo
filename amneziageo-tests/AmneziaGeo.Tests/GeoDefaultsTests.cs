using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// The default geo sources reach a fresh install whole and an older one only by what joined the set since, each in
/// front of the default that follows it, without bringing back what the owner removed or overwriting a held name.
/// </summary>
public sealed class GeoDefaultsTests : IAsyncLifetime
{
    private const string Zkeenip = "https://github.com/jameszeroX/zkeen-ip/releases/latest/download/zkeenip.dat";
    private const string Geosite = "https://github.com/Loyalsoldier/v2ray-rules-dat/releases/latest/download/geosite.dat";
    private const string Geoip = "https://github.com/Loyalsoldier/v2ray-rules-dat/releases/latest/download/geoip.dat";
    private const string SiteRu = "https://github.com/runetfreedom/russia-blocked-geosite/releases/latest/download/geosite-ru-only.dat";
    private const string IpRu = "https://github.com/runetfreedom/russia-blocked-geoip/releases/latest/download/geoip-ru-only.dat";
    private const string Ag = "https://raw.githubusercontent.com/bor-project/amneziageo-geo/release/geoip.dat";
    private const string AgSite = "https://raw.githubusercontent.com/bor-project/amneziageo-geo/release/geosite.dat";
    private const string Mine = "https://example.org/mine.dat";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"ageo-geo-{Guid.NewGuid():N}.db");
    private SqliteStateStore _store = null!;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_path);
        await _store.InitializeAsync();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _store.ClearPool();
        foreach (var path in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task AFreshInstallTakesZkeenipFirst()
    {
        var added = await GeoDefaults.SeedAsync(_store, null, null, CancellationToken.None);
        var held = await _store.ListGeoSourcesAsync();

        Assert.True(added);
        Assert.Equal([Zkeenip, Geosite, Geoip, SiteRu, IpRu], held.Select(row => row.Url));
        Assert.Equal("zkeenip", held[0].Name);
        Assert.Equal([1, 2, 3, 4, 5], held.Select(row => row.Position));
        Assert.Equal("6", await _store.GetSettingAsync("geo.seed-version"));
    }

    [Fact]
    public async Task AnInstallOfTheSecondSetTakesZkeenipOnTopOnce()
    {
        await HeldAsync("2", ("geosite-1", Geosite), ("geoip-2", Geoip), ("geosite-3", SiteRu), ("geoip-4", IpRu));

        var added = await GeoDefaults.SeedAsync(_store, null, null, CancellationToken.None);
        var again = await GeoDefaults.SeedAsync(_store, null, null, CancellationToken.None);
        var held = await _store.ListGeoSourcesAsync();

        Assert.True(added);
        Assert.False(again);
        Assert.Equal(["zkeenip", "geosite-1", "geoip-2", "geosite-3", "geoip-4"], held.Select(row => row.Name));
        Assert.Equal([1, 2, 3, 4, 5], held.Select(row => row.Position));
    }

    [Fact]
    public async Task AnInstallOfTheThirdSetWaitsForTheServersDatabases()
    {
        await HeldAsync("3", ("geoip-1", Zkeenip), ("geosite-2", Geosite), ("geoip-3", Geoip), ("geosite-4", SiteRu), ("geoip-5", IpRu));

        var added = await GeoDefaults.SeedAsync(_store, null, null, CancellationToken.None);
        var again = await GeoDefaults.SeedAsync(_store, null, null, CancellationToken.None);
        var held = await _store.ListGeoSourcesAsync();

        Assert.False(added);
        Assert.False(again);
        Assert.Equal([Zkeenip, Geosite, Geoip, SiteRu, IpRu], held.Select(row => row.Url));
        Assert.Equal([1, 2, 3, 4, 5], held.Select(row => row.Position));
    }

    [Fact]
    public async Task ADefaultRemovedByTheOwnerIsNotBroughtBack()
    {
        await HeldAsync("2", ("geoip-2", Geoip), ("geosite-3", SiteRu), ("geoip-4", IpRu));

        await GeoDefaults.SeedAsync(_store, null, null, CancellationToken.None);
        var held = await _store.ListGeoSourcesAsync();

        Assert.Equal([Zkeenip, Geoip, SiteRu, IpRu], held.Select(row => row.Url));
    }

    [Fact]
    public async Task AnInstallOfTheFirstSetTakesWhatJoinedSinceInItsPlaces()
    {
        await HeldAsync(null, ("geosite-1", Geosite), ("geoip-2", Geoip));

        await GeoDefaults.SeedAsync(_store, null, null, CancellationToken.None);
        var held = await _store.ListGeoSourcesAsync();

        Assert.Equal([Zkeenip, Geosite, Geoip, SiteRu, IpRu], held.Select(row => row.Url));
        Assert.Equal(["zkeenip", "geosite-1", "geoip-2", "geosite-4", "geoip-5"], held.Select(row => row.Name));
    }

    [Fact]
    public async Task ADefaultHeldUnderItsAddressIsNotAddedTwice()
    {
        await HeldAsync("2", ("geosite-1", Geosite), ("geoip-2", Geoip), ("geosite-3", SiteRu), ("geoip-4", IpRu), ("geoip-5", Zkeenip), ("geoip-6", Ag), ("geosite-7", AgSite));

        var added = await GeoDefaults.SeedAsync(_store, null, null, CancellationToken.None);
        var held = await _store.ListGeoSourcesAsync();

        Assert.False(added);
        Assert.Single(held, row => row.Url == Zkeenip);
        Assert.Single(held, row => row.Url == Ag);
        Assert.Single(held, row => row.Url == AgSite);
    }

    [Fact]
    public async Task ANameAlreadyTakenIsNotOverwritten()
    {
        await HeldAsync(null, ("geosite-1", Geosite), ("geoip-2", Geoip), ("geosite-5", Mine));

        await GeoDefaults.SeedAsync(_store, null, null, CancellationToken.None);
        var held = await _store.ListGeoSourcesAsync();

        Assert.Equal(Mine, held.Single(row => row.Name == "geosite-5").Url);
        Assert.Equal("geosite-6", held.Single(row => row.Url == SiteRu).Name);
    }

    [Fact]
    public async Task ServerSourcesAreRestoredWithoutChangingCustomSources()
    {
        var ct = CancellationToken.None;
        await GeoDefaults.SeedAsync(_store, null, null, ct).ConfigureAwait(false);
        var mine = new GeoSource("amneziageo", "geoip", Mine, 8);
        await _store.SaveGeoSourceAsync(mine, ct).ConfigureAwait(false);
        var ip = new OfferedSource("amneziageo", "geoip", Ag, "https://vpn.example.net/api/geo-data/geoip.dat", new string('a', 64));
        var site = new OfferedSource("amneziageo-geosite", "geosite", AgSite, "https://vpn.example.net/api/geo-data/geosite.dat");

        var taken = await OfferedLists.TakeSourcesAsync(_store, [ip, site], ct).ConfigureAwait(false);
        Assert.Equal(2, taken.Added.Count);
        var seededIp = taken.Added.Single(source => source.DefaultKey == ip.Name);
        Assert.Equal(ip.Mirror, seededIp.Url);
        Assert.Equal(ip.Pin, seededIp.Pin);
        Assert.NotEqual(mine.Name, seededIp.Name);
        await _store.SaveGeoSourceAsync(seededIp with { Url = "https://example.net/edit.dat", Pin = string.Empty }, ct).ConfigureAwait(false);
        var seededSite = taken.Added.Single(source => source.DefaultKey == site.Name);
        await _store.RemoveGeoSourceAsync(seededSite.Name, ct).ConfigureAwait(false);
        await _store.RemoveGeoSourceAsync("zkeenip", ct).ConfigureAwait(false);

        var afterHello = await OfferedLists.TakeSourcesAsync(_store, [ip, site], ct).ConfigureAwait(false);
        Assert.False(afterHello.Any);
        var restored = await GeoDefaults.RestoreAsync(_store, ct).ConfigureAwait(false);
        Assert.Equal(7, restored.Count);
        Assert.Contains(restored, source => source.DefaultKey == site.Name && source.Url == site.Mirror);
        Assert.Contains(restored, source => source.Name == seededIp.Name && source.Url == ip.Mirror && source.Pin == ip.Pin);
        Assert.Contains(restored, source => source.DefaultKey == "zkeenip");
        Assert.Equal(mine, (await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false)).Single(source => source.Name == mine.Name));
    }

    // Puts the sources at the places 1, 2, ... in the order given, and the mark of the set when there is one.
    private async Task HeldAsync(string? stamp, params (string Name, string Url)[] rows)
    {
        for (var index = 0; index < rows.Length; index++)
        {
            var kind = rows[index].Name.StartsWith("geoip", StringComparison.Ordinal) ? "geoip" : "geosite";
            await _store.SaveGeoSourceAsync(new GeoSource(rows[index].Name, kind, rows[index].Url, index + 1));
        }

        if (stamp is not null)
        {
            await _store.SetSettingAsync("geo.seed-version", stamp);
        }
    }
}
