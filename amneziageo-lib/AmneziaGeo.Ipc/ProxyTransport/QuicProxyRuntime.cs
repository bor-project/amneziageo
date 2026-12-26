using System.Runtime.Versioning;
using System.Net.Quic;
using System.Runtime.InteropServices;

namespace AmneziaGeo.Ipc;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("windows")]
internal static class QuicProxyRuntime
{
    private const uint GlobalSettings = 0x01000005;
    private const uint GlobalTlsProvider = 0x0100000A;
    private const uint OpenSsl = 1;
    private const ulong DatagramReceiveSetting = 1UL << 26;
    private const byte DatagramReceiveFlag = 1 << 3;
    private static readonly Lazy<bool> Available = new(Initialize);

    internal static bool IsAvailable => Available.Value;

    private static unsafe bool Initialize()
    {
        if (!TryLoad(out var library))
        {
            return false;
        }

        if (!NativeLibrary.TryGetExport(library, "MsQuicOpenVersion", out var openExport)
            || !NativeLibrary.TryGetExport(library, "MsQuicClose", out var closeExport))
        {
            NativeLibrary.Free(library);
            return false;
        }

        var open = (delegate* unmanaged[Cdecl]<uint, ApiTable**, int>)openExport;
        var close = (delegate* unmanaged[Cdecl]<ApiTable*, void>)closeExport;
        var table = default(ApiTable*);
        if (open(2, &table) != 0)
        {
            NativeLibrary.Free(library);
            return false;
        }

        var keep = false;
        try
        {
            var size = (uint)sizeof(uint);
            var provider = 0U;
            var result = table->GetParam(0, GlobalTlsProvider, &size, &provider);
            if (result != 0 || provider != OpenSsl)
            {
                return false;
            }

            var settings = new Settings
            {
                Fields = DatagramReceiveSetting,
                TransportFlags = DatagramReceiveFlag,
            };
            result = table->SetParam(0, GlobalSettings, (uint)sizeof(Settings), &settings);
            if (result != 0)
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                AppContext.SetSwitch("System.Net.Quic.AppLocalMsQuic", true);
            }

            keep = QuicConnection.IsSupported;
            return keep;
        }
        finally
        {
            if (!keep)
            {
                close(table);
                NativeLibrary.Free(library);
            }
        }
    }

    private static bool TryLoad(out nint library)
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(AppContext.BaseDirectory, "msquic.dll");
            return NativeLibrary.TryLoad(path, out library);
        }

        var appLocalLibrary = Path.Combine(AppContext.BaseDirectory, "libmsquic.so.2");
        if (NativeLibrary.TryLoad(appLocalLibrary, out library))
        {
            return true;
        }

        var assembly = typeof(QuicConnection).Assembly;
        return NativeLibrary.TryLoad("libmsquic.so.2", assembly, null, out library)
            || NativeLibrary.TryLoad("libmsquic", assembly, null, out library);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly unsafe struct ApiTable
    {
        private readonly nint _setContext;
        private readonly nint _getContext;
        private readonly nint _setCallbackHandler;
        internal readonly delegate* unmanaged<nint, uint, uint, void*, int> SetParam;
        internal readonly delegate* unmanaged<nint, uint, uint*, void*, int> GetParam;
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct Settings
    {
        [FieldOffset(0)]
        internal ulong Fields;

        [FieldOffset(106)]
        internal byte TransportFlags;
    }
}
