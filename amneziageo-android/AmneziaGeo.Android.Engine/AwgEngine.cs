using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace AmneziaGeo.Android.Engine;

/// <summary>
/// Managed wrapper over the amneziawg-go c-shared native library.
/// </summary>
internal static partial class AwgEngine
{
    private const string Lib = "amneziawg-go";
    private static readonly ConcurrentDictionary<int, Action> _liveWatchers = new();
    private static readonly ConcurrentDictionary<int, Action> _peerWatchers = new();

    // Кто отпускает сокет мимо туннеля.
    private static Func<int, bool>? _protect;

    // Кто называет владельца соединения.
    private static Func<int, uint, ushort, uint, ushort, int>? _owner;

    // Кто отпускает сокет пробы мимо туннеля.
    private static Func<int, bool>? _probeProtect;

    /// <summary>
    /// Движок молчит.
    /// </summary>
    public const int LogSilent = 0;

    /// <summary>
    /// Движок пишет только ошибки.
    /// </summary>
    public const int LogError = 1;

    /// <summary>
    /// Движок пишет каждое своё решение.
    /// </summary>
    public const int LogVerbose = 2;

    /// <summary>
    /// Starts the tunnel on an established tun fd with the call that excuses a socket from the tunnel; returns an
    /// engine handle.
    /// </summary>
    public static unsafe int TurnOn(string settings, int tunFd, int logLevel, Func<int, bool> protect)
    {
        _protect = protect;
        return TurnOnNative(settings, tunFd, logLevel, &ProtectNative);
    }

    /// <summary>
    /// Stops the tunnel by handle.
    /// </summary>
    public static void TurnOff(int handle)
    {
        _liveWatchers.TryRemove(handle, out _);
        _peerWatchers.TryRemove(handle, out _);
        TurnOffNative(handle);
    }

    /// <summary>
    /// Reads the running configuration over UAPI.
    /// </summary>
    public static string? GetConfig(int handle)
    {
        return Take(GetConfigNative(handle));
    }

    /// <summary>
    /// Drops the session keys of the peers, so the next packet opens a handshake.
    /// </summary>
    public static bool Renew(int handle)
    {
        return RenewNative(handle) > 0;
    }

    /// <summary>
    /// Binds the socket of the engine to another source port and excuses it from the tunnel.
    /// </summary>
    public static bool Rebind(int handle)
    {
        return RebindNative(handle) == 0;
    }

    /// <summary>
    /// Hands the shim the ranges it decides on its own, one "cidr=role" a line.
    /// </summary>
    public static bool SetVerdicts(int handle, string spec)
    {
        return SetVerdictsNative(handle, spec) == 0;
    }

    /// <summary>
    /// Announces a tun swap to the shim.
    /// </summary>
    public static bool PrepareSwap(int handle, bool pending)
    {
        return PrepareSwapNative(handle, pending ? 1 : 0) == 0;
    }

    /// <summary>
    /// Puts a new tun under the running engine and closes the previous one.
    /// </summary>
    public static bool SwapTun(int handle, int tunFd)
    {
        return SwapTunNative(handle, tunFd) == 0;
    }

    /// <summary>
    /// Sets the idle window the shim keeps an address for.
    /// </summary>
    public static bool SetVerdictTtl(int handle, int seconds)
    {
        return SetVerdictTtlNative(handle, seconds) == 0;
    }

    /// <summary>
    /// Reads the addresses the session has touched, one "address role age" a line.
    /// </summary>
    public static string? LiveAddresses(int handle)
    {
        return Take(LiveAddressesNative(handle));
    }

    public static unsafe bool WatchLiveAddresses(int handle, Action changed)
    {
        _liveWatchers[handle] = changed;
        if (WatchLiveAddressesNative(handle, &LiveAddressesChanged) == 0)
        {
            return true;
        }

        _liveWatchers.TryRemove(handle, out _);
        return false;
    }

    public static void StopWatchingLiveAddresses(int handle)
    {
        _liveWatchers.TryRemove(handle, out _);
    }

    public static unsafe bool WatchPeerActivity(int handle, Action changed)
    {
        _peerWatchers[handle] = changed;
        try
        {
            if (WatchPeerActivityNative(handle, &PeerActivity) == 0)
            {
                return true;
            }
        }
        catch (EntryPointNotFoundException ex)
        {
            global::Android.Util.Log.Warn("AwgEngine", "peer activity notifications are unavailable: " + ex);
        }

        _peerWatchers.TryRemove(handle, out _);
        return false;
    }

    public static unsafe void StopWatchingPeerActivity(int handle)
    {
        if (_peerWatchers.TryRemove(handle, out _))
        {
            WatchPeerActivityNative(handle, null);
        }
    }

    [UnmanagedCallersOnly]
    private static void PeerActivity(int handle)
    {
        if (_peerWatchers.TryGetValue(handle, out var changed))
        {
            changed();
        }
    }

    [UnmanagedCallersOnly]
    private static void LiveAddressesChanged(int handle)
    {
        if (_liveWatchers.TryGetValue(handle, out var changed))
        {
            changed();
        }
    }

    /// <summary>
    /// Hands the shim the addresses of an earlier session, shaped as <see cref="LiveAddresses"/> returns them.
    /// Answers how many were taken.
    /// </summary>
    public static int PreloadLive(int handle, string text)
    {
        return string.IsNullOrEmpty(text) ? 0 : Math.Max(PreloadLiveNative(handle, text), 0);
    }

    /// <summary>
    /// Reads what the verdict layer and its forwarder have counted.
    /// </summary>
    public static string? Stats(int handle)
    {
        return Take(StatsNative(handle));
    }

    /// <summary>
    /// Reads what the runtime of the engine holds: bytes in use, held free, returned to the system and taken from
    /// it, then its goroutines and collections.
    /// </summary>
    public static string? Memory()
    {
        return Take(MemoryNative());
    }

    /// <summary>
    /// Makes the runtime of the engine collect and give its free memory back to the system.
    /// </summary>
    public static void ReturnMemory()
    {
        ReturnMemoryNative();
    }

    // Reads a text the engine allocated and frees it.
    private static unsafe string? Take(IntPtr text)
    {
        if (text == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(text);
        }
        finally
        {
            NativeMemory.Free((void*)text);
        }
    }

    /// <summary>
    /// Turns on the shim's own stack, which carries the streams a direct verdict names past the tunnel.
    /// </summary>
    public static bool SetTcpDirect(int handle, bool enabled)
    {
        return SetTcpDirectNative(handle, enabled ? 1 : 0) == 0;
    }

    /// <summary>
    /// Points the shim at the relay that decides streams, with the call that tells whose connection it is: 1 for
    /// this process, 2 for an application the rules name, 0 for the rest. A split list also decides datagrams by
    /// that answer.
    /// </summary>
    public static unsafe bool SetRelay(int handle, int port, bool split, Func<int, uint, ushort, uint, ushort, int> owner)
    {
        _owner = owner;
        return SetRelayNative(handle, port, split ? 1 : 0, &OwnerNative) == 0;
    }

    /// <summary>
    /// Asks a server for a handshake on an engine that carries nothing: true when it answered, false when it kept
    /// silent for the wait, null when the engine did not start.
    /// </summary>
    public static unsafe bool? Probe(string settings, Func<int, bool> protect, int waitMs, int logLevel)
    {
        _probeProtect = protect;
        return ProbeNative(settings, &ProbeProtectNative, waitMs, logLevel) switch
        {
            1 => true,
            0 => false,
            _ => null,
        };
    }

    [UnmanagedCallersOnly]
    private static int ProbeProtectNative(int fd)
    {
        var protect = _probeProtect;
        if (protect is null)
        {
            return 0;
        }

        try
        {
            return protect(fd) ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static int OwnerNative(int protocol, uint source, ushort sourcePort, uint destination, ushort destinationPort)
    {
        var owner = _owner;
        if (owner is null)
        {
            return 0;
        }

        try
        {
            return owner(protocol, source, sourcePort, destination, destinationPort);
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    private static int ProtectNative(int fd)
    {
        var protect = _protect;
        if (protect is null)
        {
            return 0;
        }

        try
        {
            return protect(fd) ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    [LibraryImport(Lib, EntryPoint = "wgTurnOn", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int TurnOnNative(string settings, int tunFd, int logLevel, delegate* unmanaged<int, int> protect);

    [LibraryImport(Lib, EntryPoint = "wgTurnOff")]
    private static partial void TurnOffNative(int handle);

    [LibraryImport(Lib, EntryPoint = "wgGetConfig")]
    private static partial IntPtr GetConfigNative(int handle);

    [LibraryImport(Lib, EntryPoint = "wgRenew")]
    private static partial int RenewNative(int handle);

    [LibraryImport(Lib, EntryPoint = "wgRebind")]
    private static partial int RebindNative(int handle);

    [LibraryImport(Lib, EntryPoint = "wgSetVerdicts", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetVerdictsNative(int handle, string spec);

    [LibraryImport(Lib, EntryPoint = "wgSetTcpDirect")]
    private static partial int SetTcpDirectNative(int handle, int enable);

    [LibraryImport(Lib, EntryPoint = "wgPrepareSwap")]
    private static partial int PrepareSwapNative(int handle, int pending);

    [LibraryImport(Lib, EntryPoint = "wgSwapTun")]
    private static partial int SwapTunNative(int handle, int tunFd);

    [LibraryImport(Lib, EntryPoint = "wgSetVerdictTtl")]
    private static partial int SetVerdictTtlNative(int handle, int seconds);

    [LibraryImport(Lib, EntryPoint = "wgTunnelStats")]
    private static partial IntPtr StatsNative(int handle);

    [LibraryImport(Lib, EntryPoint = "wgMemory")]
    private static partial IntPtr MemoryNative();

    [LibraryImport(Lib, EntryPoint = "wgReturnMemory")]
    private static partial void ReturnMemoryNative();

    [LibraryImport(Lib, EntryPoint = "wgLiveAddresses")]
    private static partial IntPtr LiveAddressesNative(int handle);

    [LibraryImport(Lib, EntryPoint = "wgWatchPeerActivity")]
    private static unsafe partial int WatchPeerActivityNative(int handle, delegate* unmanaged<int, void> changed);

    [LibraryImport(Lib, EntryPoint = "wgWatchLiveAddresses")]
    private static unsafe partial int WatchLiveAddressesNative(int handle, delegate* unmanaged<int, void> changed);

    [LibraryImport(Lib, EntryPoint = "wgPreloadLive", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int PreloadLiveNative(int handle, string text);

    [LibraryImport(Lib, EntryPoint = "wgSetRelay")]
    private static unsafe partial int SetRelayNative(int handle, int port, int split, delegate* unmanaged<int, uint, ushort, uint, ushort, int> owner);

    [LibraryImport(Lib, EntryPoint = "wgProbe", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int ProbeNative(string settings, delegate* unmanaged<int, int> protect, int waitMs, int logLevel);
}