using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

internal static class QuicProxyProtocol
{
    private const ulong Settings = 4;
    private const ulong ExtendedConnect = 8;
    private const ulong Datagram = 0x33;
    private const ulong WebTransport = 0x2b603742;
    private const ulong WebTransportSessions = 0xc671706a;
    private const ulong WebTransportStream = 0x41;
    private const int MaxFrame = 16384;
    private const int Headers = 1;
    private static readonly int[] StaticStatus = [103, 200, 304, 404, 503];
    private static readonly int[] MoreStaticStatus = [100, 204, 206, 302, 400, 403, 421, 425, 500];
    private static readonly string TokenHeader = Base64Url.EncodeToString("""{"alg":"HS256","typ":"JWT"}"""u8);

    internal static byte[] ControlStream()
    {
        using var settings = new MemoryStream();
        WriteInteger(settings, ExtendedConnect);
        WriteInteger(settings, 1);
        WriteInteger(settings, Datagram);
        WriteInteger(settings, 1);
        WriteInteger(settings, WebTransport);
        WriteInteger(settings, 1);
        WriteInteger(settings, WebTransportSessions);
        WriteInteger(settings, 1);
        var payload = settings.ToArray();

        using var control = new MemoryStream();
        WriteInteger(control, 0);
        WriteFrame(control, Settings, payload);
        return control.ToArray();
    }

    internal static byte[] ConnectRequest(OfferedProxy proxy)
    {
        using var block = new MemoryStream();
        block.WriteByte(0);
        block.WriteByte(0);
        var host = proxy.Host.Contains(':', StringComparison.Ordinal) ? $"[{proxy.Host}]" : proxy.Host;
        var port = proxy.Port.ToString(CultureInfo.InvariantCulture);
        var authority = host + ":" + port;
        var path = "/" + proxy.Path + "/events";
        WriteField(block, ":method", "CONNECT");
        WriteField(block, ":scheme", "https");
        WriteField(block, ":authority", authority);
        WriteField(block, ":path", path);
        WriteField(block, ":protocol", "webtransport");
        if (!proxy.Anonymous)
        {
            var bearer = "Bearer " + proxy.Auth.Credential;
            WriteField(block, "authorization", bearer);
        }

        var fields = block.ToArray();
        using var request = new MemoryStream();
        WriteFrame(request, Headers, fields);
        return request.ToArray();
    }

    internal static async Task ReadSettingsAsync(Stream control, CancellationToken ct)
    {
        var type = await ReadIntegerAsync(control, ct).ConfigureAwait(false);
        if (type != Settings)
        {
            throw Fault("settings", "missing-settings");
        }

        var payload = await ReadPayloadAsync(control, ct).ConfigureAwait(false);
        var settings = ParseSettings(payload);
        if (settings.GetValueOrDefault(ExtendedConnect) != 1
            || settings.GetValueOrDefault(Datagram) != 1
            || (settings.GetValueOrDefault(WebTransport) != 1 && settings.GetValueOrDefault(WebTransportSessions) == 0))
        {
            throw Fault("settings", "webtransport-required");
        }
    }

    internal static async Task ReadConnectResponseAsync(Stream stream, CancellationToken ct)
    {
        for (var index = 0; index < 32; index++)
        {
            var type = await ReadIntegerAsync(stream, ct).ConfigureAwait(false);
            if (type is 0 or Settings)
            {
                throw Fault("connect", "missing-headers");
            }

            var payload = await ReadPayloadAsync(stream, ct).ConfigureAwait(false);
            if (type != Headers)
            {
                continue;
            }

            var status = ReadStatus(payload);
            if (status < 200)
            {
                continue;
            }

            if (status != 200)
            {
                var code = status is 400 or 401 or 403 ? "proxy-auth" : "proxy-bad-answer";
                throw new TransportProxyFault(code, new("connect", "http-status", status));
            }

            return;
        }

        throw Fault("connect", "missing-headers");
    }

    private static int ReadStatus(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 3 || payload[0] != 0 || payload[1] != 0)
        {
            throw Fault("connect", "qpack-prefix");
        }

        var block = payload[2..];
        var flags = block[0];
        if ((flags & 0xC0) == 0xC0)
        {
            var index = ReadFieldLength(ref block, 6);
            return StaticStatusOf(index);
        }

        if ((flags & 0xD0) == 0x50)
        {
            var index = ReadFieldLength(ref block, 4);
            _ = StaticStatusOf(index);
            var field = ReadText(ref block, 7, out var huffman);
            return XHttpProbeClient.DecodeStatus(field, huffman) ?? throw Fault("connect", "invalid-field");
        }

        if ((flags & 0xE0) == 0x20)
        {
            var name = ReadText(ref block, 3, out var huffmanName);
            if (XHttpProbeClient.IsStatusName(name, huffmanName))
            {
                var field = ReadText(ref block, 7, out var huffman);
                return XHttpProbeClient.DecodeStatus(field, huffman) ?? throw Fault("connect", "invalid-field");
            }
        }

        throw Fault("connect", "qpack-status");
    }

    private static int StaticStatusOf(int index) => index switch
    {
        >= 24 and <= 28 => StaticStatus[index - 24],
        >= 63 and <= 71 => MoreStaticStatus[index - 63],
        _ => throw Fault("connect", "qpack-status"),
    };

    private static ReadOnlySpan<byte> ReadText(ref ReadOnlySpan<byte> block, int bits, out bool huffman)
    {
        if (block.IsEmpty)
        {
            throw Fault("connect", "qpack-string");
        }

        huffman = (block[0] & (1 << bits)) != 0;
        var length = ReadFieldLength(ref block, bits);
        if (length > block.Length)
        {
            throw Fault("connect", "qpack-string");
        }

        var text = block[..length];
        block = block[length..];
        return text;
    }

    private static int ReadFieldLength(ref ReadOnlySpan<byte> block, int bits)
    {
        if (block.IsEmpty)
        {
            throw Fault("connect", "qpack-integer");
        }

        var mask = (1 << bits) - 1;
        var value = block[0] & mask;
        block = block[1..];
        if (value != mask)
        {
            return value;
        }

        for (var shift = 0; shift <= 14 && !block.IsEmpty; shift += 7)
        {
            var current = block[0];
            block = block[1..];
            value += (current & 0x7f) << shift;
            if ((current & 0x80) == 0)
            {
                return value;
            }
        }

        throw Fault("connect", "qpack-integer");
    }

    private static Dictionary<ulong, ulong> ParseSettings(ReadOnlySpan<byte> data)
    {
        var settings = new Dictionary<ulong, ulong>();
        while (!data.IsEmpty)
        {
            var id = ReadInteger(ref data);
            var value = ReadInteger(ref data);
            if (!settings.TryAdd(id, value))
            {
                throw Fault("settings", "duplicate-setting");
            }
        }

        return settings;
    }

    internal static byte[] OpenDatagrams(long session, string targetHost, int targetPort)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var identity = new Guid(key.AsSpan(0, 16), bigEndian: true);
        var target = new { id = identity, p = new { Udp = new { timeout = default(int?) } }, r = targetHost, rp = targetPort };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(target);
        var metadata = Base64Url.EncodeToString(bytes);
        var prefix = TokenHeader + "." + metadata;
        var message = Encoding.ASCII.GetBytes(prefix);
        var mac = HMACSHA256.HashData(key, message);
        var signature = Base64Url.EncodeToString(mac);
        var token = prefix + "." + signature;
        var tokenBytes = Encoding.ASCII.GetBytes(token);

        using var stream = new MemoryStream();
        WriteInteger(stream, WebTransportStream);
        WriteInteger(stream, checked((ulong)session));
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)tokenBytes.Length));
        stream.Write(length);
        stream.Write(tokenBytes);
        return stream.ToArray();
    }

    internal static async ValueTask<ulong> ReadIntegerAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[8];
        var first = buffer.AsMemory(0, 1);
        await stream.ReadExactlyAsync(first, ct).ConfigureAwait(false);
        var count = 1 << (buffer[0] >> 6);
        var rest = buffer.AsMemory(1, count - 1);
        await stream.ReadExactlyAsync(rest, ct).ConfigureAwait(false);
        ReadOnlySpan<byte> value = buffer.AsSpan(0, count);
        return ReadInteger(ref value);
    }

    private static ulong ReadInteger(ref ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty)
        {
            throw Fault("http3", "truncated-integer");
        }

        var count = 1 << (source[0] >> 6);
        if (source.Length < count)
        {
            throw Fault("http3", "truncated-integer");
        }

        var value = (ulong)(source[0] & 0x3f);
        for (var index = 1; index < count; index++)
        {
            value = (value << 8) | source[index];
        }

        source = source[count..];
        return value;
    }

    private static async Task<byte[]> ReadPayloadAsync(Stream input, CancellationToken ct)
    {
        var length = await ReadIntegerAsync(input, ct).ConfigureAwait(false);
        if (length > MaxFrame)
        {
            throw Fault("http3", "frame-limit");
        }

        var bytes = new byte[(int)length];
        await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return bytes;
    }

    private static void WriteInteger(Stream output, ulong value)
    {
        var count = value switch
        {
            < (1UL << 6) => 1,
            < (1UL << 14) => 2,
            < (1UL << 30) => 4,
            < (1UL << 62) => 8,
            _ => throw Fault("http3", "integer-limit"),
        };
        var mask = count switch { 1 => 0UL, 2 => 1UL << 14, 4 => 2UL << 30, _ => 3UL << 62 };
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, mask | value);
        output.Write(bytes[(8 - count)..]);
    }

    private static void WriteFrame(Stream output, ulong type, ReadOnlySpan<byte> payload)
    {
        WriteInteger(output, type);
        WriteInteger(output, (ulong)payload.Length);
        output.Write(payload);
    }

    private static void WriteField(Stream output, string name, string value)
    {
        var field = Encoding.UTF8.GetBytes(name);
        var text = Encoding.UTF8.GetBytes(value);
        WriteFieldLength(output, field.Length, 3, 0x30);
        output.Write(field);
        WriteFieldLength(output, text.Length, 7, 0);
        output.Write(text);
    }

    private static void WriteFieldLength(Stream output, int value, int bits, int flags)
    {
        var mask = (1 << bits) - 1;
        output.WriteByte((byte)(flags | Math.Min(value, mask)));
        if (value < mask)
        {
            return;
        }

        value -= mask;
        while (value >= 128)
        {
            output.WriteByte((byte)((value & 127) | 128));
            value >>= 7;
        }

        output.WriteByte((byte)value);
    }

    private static TransportProxyFault Fault(string stage, string reason)
    {
        var detail = new InvalidDataException($"{stage}: {reason}");
        return new TransportProxyFault("proxy-bad-answer", new("connect", "invalid-field", Field: "response"), detail);
    }
}
