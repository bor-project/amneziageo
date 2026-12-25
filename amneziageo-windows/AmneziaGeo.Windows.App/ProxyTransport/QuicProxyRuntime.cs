using System.Net.Quic;
using System.Runtime.InteropServices;

namespace AmneziaGeo.Windows.App;

internal static class QuicProxyRuntime
{
    private const uint GlobalSettings = 0x01000005;
    private const uint GlobalTlsProvider = 0x0100000A;
    private const uint OpenSsl = 1;
    private const ulong DatagramReceiveSetting = 1UL << 26;
    private const byte DatagramReceiveFlag = 1 << 3;
    private static readonly Lazy<bool> Available = new(Initialize);

    internal static bool IsAvailable => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        && RuntimeInformation.ProcessArchitecture == Architecture.X64
        && Available.Value;

    private static unsafe bool Initialize()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "msquic.dll");
        if (!NativeLibrary.TryLoad(path, out var library))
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

            AppContext.SetSwitch("System.Net.Quic.AppLocalMsQuic", true);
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
