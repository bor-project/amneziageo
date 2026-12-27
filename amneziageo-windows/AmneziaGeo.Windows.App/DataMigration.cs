using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Переносит библиотеку из общего каталога в профиль пользователя.
/// </summary>
internal static class DataMigration
{
    public static void SeedFromProgramData(ILogger logger)
    {
        var target = AppDataRoot.Base();
        if (AppDataRoot.IsMachineRoot(target))
        {
            return;
        }

        var source = AppDataRoot.MachineBase();
        Seed(source, target, logger);
    }

    internal static void Seed(string source, string target, ILogger logger)
    {
        var legacy = Path.Combine(source, "state.db");
        var destination = Path.Combine(target, "state.db");
        if (!File.Exists(legacy) || string.Equals(legacy, destination, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            if (!File.Exists(destination))
            {
                var staging = Path.Combine(target, $".migration-{Guid.NewGuid():N}");
                Directory.CreateDirectory(staging);
                try
                {
                    var staged = Path.Combine(staging, "state.db");
                    ProfileDatabaseFiles.Copy(legacy, staged);
                    ProfileDatabaseFiles.Replace(staged, destination);
                }
                finally
                {
                    Directory.Delete(staging, true);
                }

                logger.LogInformation("The shared library was copied to the user profile.");
            }

            var retired = legacy + ".legacy";
            if (File.Exists(retired) || File.Exists(retired + ProfileDatabaseFiles.KeySuffix))
            {
                retired += $"-{Guid.NewGuid():N}";
            }

            ProfileDatabaseFiles.Retire(legacy, retired);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The shared library could not be migrated. The next startup will retry.");
        }
    }
}
