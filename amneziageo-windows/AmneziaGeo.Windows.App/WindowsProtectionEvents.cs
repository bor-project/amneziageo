using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml.Linq;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Matches protection events to the failed operation of a component.
/// </summary>
internal static class WindowsProtectionEvents
{
    private const string Defender = "Microsoft-Windows-Windows Defender";
    private const string DefenderLog = Defender + "/Operational";
    private const string KasperskyLog = "Kaspersky Event Log";
    private const int RecentMilliseconds = 30_000;
    private const int MaxEvents = 32;
    private const int BudgetMilliseconds = 1000;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromMilliseconds(150);
    private static readonly XNamespace Events = "http://schemas.microsoft.com/win/2004/08/events/event";

    internal sealed record Block(string Product, int EventId, DateTime TimeUtc);

    internal static Block? FindBlocker(
        string executablePath,
        DateTime sinceUtc,
        ILogger logger,
        ProtectionIssue issue = ProtectionIssue.None)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath) || issue is ProtectionIssue.GatewayOverload or ProtectionIssue.GatewayLoop)
        {
            return null;
        }

        var clock = Stopwatch.StartNew();
        var now = DateTime.UtcNow;
        var earliest = now.AddMilliseconds(-RecentMilliseconds);
        var start = sinceUtc > earliest ? sinceUtc : earliest;
        if (start > now)
        {
            return null;
        }

        foreach (var channel in new[] { KasperskyLog, DefenderLog, "Application" })
        {
            if (clock.ElapsedMilliseconds >= BudgetMilliseconds)
            {
                break;
            }

            var condition = channel == DefenderLog
                ? $"Provider[@Name='{Defender}'] and (EventID=1117 or EventID=1126)"
                : "(Provider[@Name='avp'] or Provider[@Name='AVP']) and (EventID=602 or EventID=702)";
            var filter = $"*[System[{condition} and TimeCreated[timediff(@SystemTime) <= {RecentMilliseconds}]]]";
            try
            {
                var query = new EventLogQuery(channel, PathType.LogName, filter) { ReverseDirection = true };
                using var reader = new EventLogReader(query) { BatchSize = 4 };
                for (var index = 0; index < MaxEvents && clock.ElapsedMilliseconds < BudgetMilliseconds; index++)
                {
                    using var entry = reader.ReadEvent(ReadTimeout);
                    if (entry is null)
                    {
                        break;
                    }

                    var xml = entry.ToXml();
                    var record = XElement.Parse(xml);
                    var product = Match(record, executablePath, start, now, issue);
                    if (product is not null)
                    {
                        var time = entry.TimeCreated?.ToUniversalTime() ?? now;
                        return new Block(product, entry.Id, time);
                    }
                }
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or System.Security.SecurityException
                or System.Xml.XmlException or InvalidOperationException or NotSupportedException or IOException)
            {
                logger.LogDebug(ex, "Could not read the protection events of {Channel}", channel);
            }
        }

        return null;
    }

    internal static string? Match(
        XElement record,
        string executablePath,
        DateTime sinceUtc,
        DateTime nowUtc,
        ProtectionIssue issue)
    {
        var system = record.Element(Events + "System");
        var data = record.Element(Events + "EventData");
        var timestamp = system?.Element(Events + "TimeCreated")?.Attribute("SystemTime")?.Value;
        const DateTimeStyles utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (data is null || system is null || !Path.IsPathFullyQualified(executablePath)
            || !DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, utc, out var time)
            || time < sinceUtc || time > nowUtc || (nowUtc - time).TotalMilliseconds > RecentMilliseconds)
        {
            return null;
        }

        var provider = system.Element(Events + "Provider")?.Attribute("Name")?.Value;
        var id = system.Element(Events + "EventID")?.Value;
        var channel = system.Element(Events + "Channel")?.Value;
        var launch = issue is ProtectionIssue.LaunchDenied or ProtectionIssue.GatewayDenied or ProtectionIssue.InterferenceSuspected or ProtectionIssue.None;
        var network = issue is ProtectionIssue.NetworkDenied or ProtectionIssue.GatewayDenied or ProtectionIssue.InterferenceSuspected or ProtectionIssue.None;
        if (channel == DefenderLog && provider == Defender)
        {
            if (id == "1126" && network)
            {
                var process = Field(data, "Process Name");
                return MatchesPath(process, executablePath) ? "Microsoft Defender" : null;
            }

            if (id == "1117" && launch && Field(data, "Action ID") is "2" or "3" or "10")
            {
                var error = Field(data, "Error Code");
                if (error is not ("0x00000000" or "0x0" or "0"))
                {
                    return null;
                }

                var path = Field(data, "Path");
                if (path?.StartsWith("file:_", StringComparison.OrdinalIgnoreCase) == true)
                {
                    path = path[6..];
                }

                return MatchesPath(path, executablePath) ? "Microsoft Defender" : null;
            }
        }

        if ((channel is KasperskyLog or "Application") && string.Equals(provider, "avp", StringComparison.OrdinalIgnoreCase)
            && ((launch && id == "702") || (network && id == "602"))
            && KasperskyMatch(data, executablePath, id == "702"))
        {
            return "Kaspersky";
        }

        return null;
    }

    private static string? Field(XElement data, string name)
    {
        return data.Elements(Events + "Data").FirstOrDefault(item => item.Attribute("Name")?.Value == name)?.Value;
    }

    private static bool KasperskyMatch(XElement data, string executablePath, bool launch)
    {
        var directory = Path.GetDirectoryName(executablePath);
        var file = Path.GetFileName(executablePath);
        var location = default(string);
        var name = default(string);
        foreach (var item in data.Elements(Events + "Data"))
        {
            var key = item.Attribute("Name")?.Value;
            if ((launch && key == "GNRL_EA_PARAM_7") || key == "Application Path")
            {
                location = item.Value;
            }
            else if ((launch && key == "GNRL_EA_PARAM_6") || key == "Application Name")
            {
                name = item.Value;
            }
            else if (key is null)
            {
                foreach (var line in item.Value.Split('\n', StringSplitOptions.TrimEntries))
                {
                    var separator = line.IndexOf(':');
                    if (separator <= 0)
                    {
                        continue;
                    }

                    var label = line[..separator].Trim();
                    var value = line[(separator + 1)..].Trim();
                    if (label is "Application Path" or "Application path" or @"Application\Path" or "Путь к программе" or "Путь к приложению")
                    {
                        location = value;
                    }
                    else if (label is "Application Name" or "Application name" or @"Application\Name" or "Имя программы" or "Имя приложения")
                    {
                        name = value;
                    }
                }
            }
        }

        var sameName = string.Equals(name, file, StringComparison.OrdinalIgnoreCase);
        if (!sameName && name?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true)
        {
            return false;
        }

        return MatchesPath(location, executablePath)
            || (sameName && string.Equals(location?.TrimEnd('\\'), directory, StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesPath(string? path, string executablePath)
    {
        return string.Equals(path, executablePath, StringComparison.OrdinalIgnoreCase);
    }
}
