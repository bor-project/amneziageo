using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public static class ProfileLinkImport
{
    private static readonly SemaphoreSlim _signedImports = new(1, 1);

    public static async Task<IpcAck> SaveAsync(
        IStateStore store,
        IReadOnlyList<string> args,
        bool create,
        Func<IReadOnlyList<string>, CancellationToken, Task<IpcAck>> save,
        Action<string, string> refresh,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? library = null)
    {
        if (args.Count < 2)
        {
            return await save(args, ct).ConfigureAwait(false);
        }

        var name = args[0];
        var text = args[1];
        var link = text.Trim();
        var signed = XrayLinkCodec.IsLink(link) && XrayLinkCodec.TrySplitHello(link, out _, out _);
        if (!signed && create && !XrayLinkCodec.IsLink(link))
        {
            return await save(args, ct).ConfigureAwait(false);
        }

        await _signedImports.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = signed && create
                ? await SubscriptionBinding.FindSignedConfigAsync(store, link, ct, library).ConfigureAwait(false)
                : null;
            var config = existing ?? name;
            var before = create && existing is null ? null : await CurrentAsync(config).ConfigureAwait(false);
            if (existing is null)
            {
                var current = WorkingText(text);
                var input = current == text ? args : new[] { name, current };
                var saved = await save(input, ct).ConfigureAwait(false);
                if (!saved.Ok)
                {
                    return saved;
                }

                if (before != current && XrayClientProfile.IsConfig(before))
                {
                    await ServerOfferStore.ForgetAsync(store, config, ct).ConfigureAwait(false);
                }

                if (signed)
                {
                    await RememberAsync(config, current).ConfigureAwait(false);
                }

                return saved;
            }

            if (before is null || !await IsCurrentProfileAsync(config, before).ConfigureAwait(false))
            {
                var changed = IpcMessage.Key("Agent_XrayProfileChanged");
                return new IpcAck(false, changed);
            }

            if (!await RememberAsync(config, before).ConfigureAwait(false))
            {
                var invalid = IpcMessage.Key("Config_XrayInvalid");
                return new IpcAck(false, invalid);
            }

            var message = IpcMessage.Key("Agent_ConfigImported", config);
            return new IpcAck(true, message) { ImportedConfig = config };
        }
        finally
        {
            _signedImports.Release();
        }

        Task<string?> CurrentAsync(string config)
        {
            if (library is null)
            {
                return store.GetConfigTextAsync(config, ct);
            }

            var current = library.GetValueOrDefault(config);
            return Task.FromResult(current);
        }

        async Task<bool> IsCurrentProfileAsync(string config, string current)
        {
            if (!XrayLinkCodec.IsLink(current))
            {
                return false;
            }

            var origin = await XrayOrigin.ReadAsync(store, config, ct, current).ConfigureAwait(false);
            if (origin is not null)
            {
                return true;
            }

            var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
            var held = members.FirstOrDefault(member => member.ConfigName == config && member.Present);
            if (held?.Profile is not { } profile)
            {
                return false;
            }

            var proposed = WorkingText(link);
            return profile.InitialHash.Length == 0 && profile.AppliedHash.Length == 0
                ? SubscriptionRefresher.MatchesProfile(current, profile, proposed)
                : SubscriptionRefresher.MatchesBoundProfile(current, profile, held.Present, proposed);
        }

        async Task<bool> RememberAsync(string config, string current)
        {
            var accepted = await XrayOrigin.ImportAsync(store, config, link, ct, current).ConfigureAwait(false);
            if (accepted)
            {
                refresh(config, current);
            }

            return accepted;
        }
    }

    public static async Task<IpcAck> ReadAsync(
        IStateStore store,
        IReadOnlyList<string> args,
        string current,
        CancellationToken ct)
    {
        var text = WorkingText(current);
        if (args.Count == 2 && args[1] == IpcContract.ExportLink && XrayLinkCodec.IsLink(current))
        {
            text = await XrayOrigin.ExportAsync(store, args[0], ct, current).ConfigureAwait(false) ?? text;
        }

        return new IpcAck(true, text);
    }

    private static string WorkingText(string text)
    {
        var link = text.Trim();
        if (!XrayLinkCodec.IsLink(link))
        {
            return text;
        }

        XrayLinkCodec.TrySplitHello(link, out var plain, out _);
        return plain;
    }
}
