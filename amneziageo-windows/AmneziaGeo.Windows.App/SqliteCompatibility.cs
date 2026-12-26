using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Windows.App;

internal static class SqliteCompatibility
{
    internal static void Initialize()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            return;
        }

        // Skip SQLite's packaged-app storage lookup on older Windows.
        using (StorageProbeContext.Instance.EnterContextualReflection())
        {
            RuntimeHelpers.RunClassConstructor(typeof(SqliteConnection).TypeHandle);
        }
    }

    private sealed class StorageProbeContext : AssemblyLoadContext
    {
        internal static readonly StorageProbeContext Instance = new();

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name is "Windows" or "Microsoft.Windows.SDK.NET")
            {
                throw new FileLoadException("WinRT storage is unavailable on this version of Windows.", assemblyName.Name);
            }

            return null;
        }
    }
}
