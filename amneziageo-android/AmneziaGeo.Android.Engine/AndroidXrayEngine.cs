using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Android.OS;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Android.Engine;

public sealed class AndroidXrayEngine : IDisposable
{
    private const string Library = "libamneziageo-xray.so";
    private static readonly Lazy<bool> Present = new(Load);
    private static readonly object Gate = new();
    private static readonly ProtectSocketFunction ProtectSocket = Protect;
    private static readonly FindOwnerFunction FindOwner = Owner;
    private static Func<int, bool>? _protect;
    private static Func<IPEndPoint, IPEndPoint, int, string?>? _owner;
    private bool _disposed;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProtectSocketFunction(int descriptor);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FindOwnerFunction(
        int protocol,
        IntPtr source,
        int sourcePort,
        IntPtr target,
        int targetPort,
        IntPtr name,
        int capacity);

    /// <summary>
    /// ctor
    /// </summary>
    private AndroidXrayEngine()
    {
    }

    public static bool Available => Present.Value;

    internal static AndroidXrayEngine? Start(
        string config,
        string assets,
        string dns,
        ParcelFileDescriptor tunnel,
        Func<int, bool> protect,
        Func<IPEndPoint, IPEndPoint, int, string?> owner)
    {
        lock (Gate)
        {
            if (!Available || _protect is not null)
            {
                return null;
            }

            Volatile.Write(ref _protect, protect);
            Volatile.Write(ref _owner, owner);
            var active = false;
            try
            {
                var descriptor = tunnel.Fd;
                var error = StartCore(config, assets, dns, descriptor, ProtectSocket, FindOwner);
                if (error != IntPtr.Zero)
                {
                    Free(error);
                    return null;
                }

                active = true;
                return new AndroidXrayEngine();
            }
            finally
            {
                if (!active)
                {
                    Volatile.Write(ref _protect, null);
                    Volatile.Write(ref _owner, null);
                }
            }
        }
    }

    internal static async Task<bool> ProbeAsync(CancellationToken ct)
    {
        foreach (var target in XrayTlsProbe.Targets)
        {
            ct.ThrowIfCancellationRequested();
            var result = await Task.Run(() => ProbeCore(target.Address, target.ServerName, XrayTlsProbe.Port), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool Load()
    {
        var assembly = typeof(AndroidXrayEngine).Assembly;
        if (!NativeLibrary.TryLoad(Library, assembly, null, out var library))
        {
            return false;
        }

        return NativeLibrary.TryGetExport(library, "AgXrayStart", out _)
            && NativeLibrary.TryGetExport(library, "AgXrayStop", out _)
            && NativeLibrary.TryGetExport(library, "AgXrayProbeTarget", out _)
            && NativeLibrary.TryGetExport(library, "AgXrayFree", out _);
    }

    private static int Protect(int descriptor)
    {
        var protect = Volatile.Read(ref _protect);
        try
        {
            return protect?.Invoke(descriptor) == true ? 1 : 0;
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("AndroidXrayEngine", error, "Protecting an Xray socket failed");
            return 0;
        }
    }

    private static int Owner(
        int protocol,
        IntPtr source,
        int sourcePort,
        IntPtr target,
        int targetPort,
        IntPtr name,
        int capacity)
    {
        try
        {
            var owner = Volatile.Read(ref _owner);
            var from = Marshal.PtrToStringUTF8(source);
            var to = Marshal.PtrToStringUTF8(target);
            if (owner is null || !IPAddress.TryParse(from, out var fromIp) || !IPAddress.TryParse(to, out var toIp))
            {
                return 0;
            }

            var peer = new IPEndPoint(fromIp, sourcePort);
            var destination = new IPEndPoint(toIp, targetPort);
            var package = owner(peer, destination, protocol);
            if (string.IsNullOrEmpty(package))
            {
                return 0;
            }

            var bytes = Encoding.UTF8.GetBytes(package);
            if (bytes.Length > capacity)
            {
                return 0;
            }

            Marshal.Copy(bytes, 0, name, bytes.Length);
            return bytes.Length;
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("AndroidXrayEngine", error, "Finding an Xray flow owner failed");
            return 0;
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Volatile.Write(ref _protect, null);
            Volatile.Write(ref _owner, null);
            StopCore();
        }
    }

    [DllImport(Library, EntryPoint = "AgXrayStart", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr StartCore(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string config,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string assets,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string dns,
        int descriptor,
        ProtectSocketFunction protect,
        FindOwnerFunction owner);

    [DllImport(Library, EntryPoint = "AgXrayProbeTarget", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ProbeCore(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string address,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string serverName,
        int port);

    [DllImport(Library, EntryPoint = "AgXrayStop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void StopCore();

    [DllImport(Library, EntryPoint = "AgXrayFree", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Free(IntPtr error);
}
