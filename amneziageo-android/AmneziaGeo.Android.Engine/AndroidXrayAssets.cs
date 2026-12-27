using Android.Content;

namespace AmneziaGeo.Android.Engine;

internal static class AndroidXrayAssets
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _prepared;

    public static async Task<string> PrepareAsync(Context context, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_prepared is { } prepared)
            {
                return prepared;
            }

            var root = context.NoBackupFilesDir?.AbsolutePath
                ?? throw new IOException("Xray assets directory is unavailable");
            var directory = Path.Combine(root, "xray");
            Directory.CreateDirectory(directory);
            await CopyAsync(context, directory, "geoip.dat", ct).ConfigureAwait(false);
            await CopyAsync(context, directory, "geosite.dat", ct).ConfigureAwait(false);
            _prepared = directory;
            return directory;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task CopyAsync(Context context, string directory, string name, CancellationToken ct)
    {
        var relative = $"xray/{name}";
        var target = Path.Combine(directory, name);
        var temporaryName = Path.GetRandomFileName();
        var temporary = Path.Combine(directory, temporaryName);
        try
        {
            using var source = context.Assets?.Open(relative) ?? throw new IOException("Xray asset is unavailable");
            await using (var file = File.Create(temporary))
            {
                await source.CopyToAsync(file, ct).ConfigureAwait(false);
            }

            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
