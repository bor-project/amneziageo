using AmneziaGeo.Routing;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// Identifies the agent's sockets independently of other root processes.
/// </summary>
internal sealed class HandoffGroup : IDisposable
{
    private readonly AgentLog _log;
    private readonly string? _parent;
    private bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    private HandoffGroup(AgentLog log, string path, string? parent)
    {
        _log = log;
        Path = path;
        _parent = parent;
    }

    public string Path { get; }

    public static HandoffGroup? Open(AgentLog log)
    {
        try
        {
            var current = Current();
            if (current == VpnHandoffRules.AgentGroup)
            {
                return new HandoffGroup(log, current, null);
            }

            var id = Guid.NewGuid();
            var child = VpnHandoffRules.PrivateGroup(current, id);
            if (child is null || !AppGroup.Offered)
            {
                log.Warn("tunnel", "No private cgroup for VPN recovery, direct DNS stays blocked");
                return null;
            }

            var directory = AppGroup.Root + child;
            Directory.CreateDirectory(directory);
            try
            {
                MoveSelf(child);
                return new HandoffGroup(log, child, current);
            }
            catch
            {
                AppGroup.Remove(directory);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Error("tunnel", "Could not isolate VPN recovery sockets, direct DNS stays blocked", ex);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed || _parent is null)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (Current() == Path)
            {
                MoveSelf(_parent);
            }

            var directory = AppGroup.Root + Path;
            Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("tunnel", "Could not release the VPN recovery cgroup", ex);
        }
    }

    private static string? Current()
    {
        var text = File.ReadAllText("/proc/self/cgroup");
        return CgroupHomes.Of(text);
    }

    private static void MoveSelf(string group)
    {
        var parent = group.TrimEnd('/');
        var file = $"{AppGroup.Root}{parent}/cgroup.procs";
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Write);
        stream.Write("0\n"u8);
    }
}
