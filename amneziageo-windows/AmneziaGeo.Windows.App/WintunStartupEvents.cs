using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Reads recent Wintun device start failures from Kernel-PnP.
/// </summary>
internal static class WintunStartupEvents
{
    private const string Channel = "Microsoft-Windows-Kernel-PnP/Configuration";
    private const string DevicePrefix = @"SWD\Wintun\";
    private static readonly XNamespace _events = "http://schemas.microsoft.com/win/2004/08/events/event";

    internal sealed record Failure(Guid Adapter, uint Problem, uint Status);

    internal static IReadOnlyList<Failure> Read(DateTime sinceUtc, DateTime untilUtc, ILogger logger)
    {
        var failures = new List<Failure>();
        var since = sinceUtc.ToString("O", CultureInfo.InvariantCulture);
        var until = untilUtc.ToString("O", CultureInfo.InvariantCulture);
        var filter = $"*[System[EventID=411 and TimeCreated[@SystemTime >= '{since}' and @SystemTime <= '{until}']] and EventData[Data[@Name='ServiceName']='wintun']]";
        try
        {
            var query = new EventLogQuery(Channel, PathType.LogName, filter) { ReverseDirection = true };
            using var reader = new EventLogReader(query) { BatchSize = 4 };
            var timeout = TimeSpan.FromMilliseconds(100);
            for (var index = 0; index < 4; index++)
            {
                using var entry = reader.ReadEvent(timeout);
                if (entry is null)
                {
                    break;
                }

                var eventXml = entry.ToXml();
                var record = XElement.Parse(eventXml);
                var failure = Parse(record);
                if (failure is not null)
                {
                    failures.Add(failure);
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or System.Security.SecurityException
            or System.Xml.XmlException or InvalidOperationException or NotSupportedException or IOException)
        {
            logger.LogDebug(ex, "Could not read Kernel-PnP events for Wintun");
        }

        return failures;
    }

    internal static Failure? Parse(XElement record)
    {
        var data = record.Element(_events + "EventData");
        var device = Field(data, "DeviceInstanceId");
        var problem = Field(data, "Problem");
        var status = Field(data, "Status");
        if (device is null || !device.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(device.AsSpan(DevicePrefix.Length), out var adapter)
            || !TryReadCode(problem, out var problemCode)
            || !TryReadCode(status, out var statusCode))
        {
            return null;
        }

        return new Failure(adapter, problemCode, statusCode);
    }

    private static string? Field(XElement? data, string name)
    {
        return data?.Elements(_events + "Data").FirstOrDefault(value => (string?)value.Attribute("Name") == name)?.Value;
    }

    private static bool TryReadCode(string? text, out uint code)
    {
        code = 0;
        return text?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true
            && uint.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code);
    }
}
