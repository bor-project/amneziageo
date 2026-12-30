using System.IO.Compression;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Создаёт и восстанавливает переносимую копию профиля.
/// </summary>
internal sealed class BackupService
{
    private const string Format = "amneziageo-backup";
    private const string Database = "state.db";
    private const string KeyFile = Database + ProfileDatabaseFiles.KeySuffix;
    private readonly IStateStore _store;
    private readonly ILogger<BackupService> _logger;
    private readonly Func<bool> _running;
    private readonly string _database;
    private readonly string _configs;

    /// <summary>
    /// ctor
    /// </summary>
    public BackupService(
        IStateStore store,
        ServiceManager serviceManager,
        ILogger<BackupService> logger)
    {
        _store = store;
        _logger = logger;
        _running = () => serviceManager.AgentState() == "RUNNING";
        _database = TunnelPaths.StateDbFile();
        _configs = TunnelPaths.ConfigurationsDirectory();
    }

    /// <summary>
    /// ctor
    /// </summary>
    internal BackupService(
        IStateStore store,
        ILogger<BackupService> logger,
        string root,
        Func<bool> running)
    {
        _store = store;
        _logger = logger;
        _running = running;
        _database = Path.Combine(root, Database);
        _configs = Path.Combine(root, "config");
    }

    public async Task<int> BackupAsync(string path)
    {
        var output = Path.GetFullPath(path);
        if (ProfileDatabaseFiles.Contains(_database, output))
        {
            Console.WriteLine("Choose a separate file for the backup archive.");
            return 1;
        }

        var staging = Directory.CreateTempSubdirectory("ageo-backup-");
        var archive = $"{output}.{Guid.NewGuid():N}.tmp";
        try
        {
            var snapshot = Path.Combine(staging.FullName, Database);
            await _store.BackupToAsync(snapshot).ConfigureAwait(false);
            var configs = await _store.ListConfigNamesAsync().ConfigureAwait(false);
            var created = DateTimeOffset.UtcNow;
            var version = AppVersion();
            var manifest = new BackupManifest(Format, 2, created, version, true, configs);
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(snapshot, Database, CompressionLevel.Optimal);
                var key = snapshot + ProfileDatabaseFiles.KeySuffix;
                if (File.Exists(key))
                {
                    zip.CreateEntryFromFile(key, KeyFile, CompressionLevel.NoCompression);
                }

                var entry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using var stream = entry.Open();
                await JsonSerializer.SerializeAsync(stream, manifest).ConfigureAwait(false);
            }

            File.Move(archive, output, true);
            _logger.LogInformation("Backed up {Count} configurations.", configs.Count);
            Console.WriteLine($"Backup written to {output} ({configs.Count} configurations).");
            Console.WriteLine("Keep the full archive. It contains private keys and any key needed to restore protected settings.");
            return 0;
        }
        finally
        {
            staging.Delete(true);
            File.Delete(archive);
        }
    }

    public async Task<int> RestoreAsync(string path, bool force)
    {
        if (!File.Exists(path))
        {
            Console.WriteLine("Backup not found. Check the path and try again.");
            return 1;
        }

        if (_running())
        {
            Console.WriteLine("Stop the agent before restoring the backup.");
            return 1;
        }

        var root = Path.GetDirectoryName(_database)!;
        var staging = Path.Combine(root, $".restore-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(staging);
            var staged = Path.Combine(staging, Database);
            var configs = Path.Combine(staging, "config");
            var manifest = await ExtractAsync(path, staged, configs).ConfigureAwait(false);
            await SqliteStateStore.PrepareRestoreAsync(staged, CancellationToken.None).ConfigureAwait(false);
            if (!force && !Confirm(manifest))
            {
                Console.WriteLine("Restore cancelled.");
                return 1;
            }

            await SqliteStateStore.PreserveInstallationAsync(_store, staged, CancellationToken.None).ConfigureAwait(false);
            await SqliteStateStore.ValidateBackupAsync(staged, CancellationToken.None).ConfigureAwait(false);
            var suspension = await _store.SuspendAsync().ConfigureAwait(false);
            await using (suspension.ConfigureAwait(false))
            {
                if (_running())
                {
                    Console.WriteLine("Stop the agent and retry the restore.");
                    return 1;
                }

                ProfileDatabaseFiles.Replace(staged, _database, configs, _configs);
            }

            _logger.LogInformation("Restored a profile from a version {Version} backup.", manifest.FormatVersion);
            Console.WriteLine("Profile restored. Previous files are kept next to the restored files.");
            Console.WriteLine("Run 'update-sources' to download geo data, then 'agent-install <target>' to recreate the agent.");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            _logger.LogError(ex, "Invalid profile backup.");
            Console.WriteLine("The backup could not be verified. Your profile is unchanged. Update the app and retry with the full original archive.");
            return 1;
        }
        catch (SqliteException ex)
        {
            _logger.LogError(ex, "Could not prepare the backup database.");
            Console.WriteLine("The backup could not be prepared. Your profile is unchanged. Check free disk space and try again.");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not restore the profile files.");
            Console.WriteLine("Restore failed. Close the app, check file access and try again.");
            return 1;
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, true);
            }
        }
    }

    private static async Task<BackupManifest> ExtractAsync(
        string path,
        string database,
        string configs)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = ReadEntry(zip, "manifest.json") ?? throw new InvalidDataException();
        using var stream = entry.Open();
        var manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(stream).ConfigureAwait(false);
        if (manifest is not { Format: Format, FormatVersion: 1 or 2, HasStateDb: true, Configs: not null })
        {
            throw new InvalidDataException();
        }

        var state = ReadEntry(zip, Database) ?? throw new InvalidDataException();
        state.ExtractToFile(database);
        var key = ReadEntry(zip, KeyFile);
        if (key is not null)
        {
            if (manifest.FormatVersion == 1 || key.Length != 32)
            {
                throw new InvalidDataException();
            }

            var target = database + ProfileDatabaseFiles.KeySuffix;
            key.ExtractToFile(target);
        }

        Directory.CreateDirectory(configs);
        if (manifest.FormatVersion == 1)
        {
            ExtractLegacyConfigs(zip, configs);
        }

        return manifest;
    }

    private static ZipArchiveEntry? ReadEntry(ZipArchive zip, string name)
    {
        var entries = zip.Entries.Where(item => item.FullName == name).ToArray();
        if (entries.Length > 1)
        {
            throw new InvalidDataException();
        }

        return entries.SingleOrDefault();
    }

    private static void ExtractLegacyConfigs(ZipArchive zip, string directory)
    {
        const string prefix = "Configurations/";
        foreach (var item in zip.Entries)
        {
            if (!item.FullName.StartsWith(prefix, StringComparison.Ordinal)
                || !item.FullName.EndsWith(".conf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = item.FullName[prefix.Length..];
            var invalid = Path.GetInvalidFileNameChars();
            if (name.Length == 0 || name.IndexOfAny(invalid) >= 0)
            {
                throw new InvalidDataException();
            }

            var destination = Path.Combine(directory, name);
            item.ExtractToFile(destination);
        }
    }

    private static bool Confirm(BackupManifest manifest)
    {
        Console.WriteLine($"Backup from {manifest.CreatedUtc:u}, {manifest.Configs.Count} configuration(s).");
        Console.Write("Replace the current profile? [y/N] ");
        var response = Console.ReadLine()?.Trim();
        return string.Equals(response, "y", StringComparison.OrdinalIgnoreCase);
    }

    private static string AppVersion()
    {
        return typeof(BackupService).Assembly.GetName().Version?.ToString() ?? "0";
    }
}
