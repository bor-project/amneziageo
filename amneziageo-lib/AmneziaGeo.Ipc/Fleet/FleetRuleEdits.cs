using System.Globalization;

namespace AmneziaGeo.Ipc.Fleet;

public static class FleetRuleEdits
{
    public static IpcCommand Save(
        IReadOnlyList<string> list,
        IReadOnlyDictionary<string, RuleRoute> changes)
    {
        if (changes.Count == 0)
        {
            return new IpcCommand(IpcContract.OpSaveRoutingList, list);
        }

        var count = changes.Count.ToString(CultureInfo.InvariantCulture);
        var args = new List<string> { count };
        foreach (var (token, route) in changes)
        {
            var target = route.Target.Format();
            var fallback = route.Fallback.Format();
            args.Add(token);
            args.Add(target);
            args.Add(fallback);
        }

        args.AddRange(list);
        return new IpcCommand(FleetOps.SaveRules, args);
    }

    public static bool TryRead(
        IReadOnlyList<string> args,
        out IReadOnlyList<string> list,
        out IReadOnlyDictionary<string, RuleRoute> changes)
    {
        var edits = new Dictionary<string, RuleRoute>(StringComparer.Ordinal);
        changes = edits;
        list = [];
        if (args.Count < 6 || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || count < 1 || count > (args.Count - 3) / 3)
        {
            return false;
        }

        var first = 1 + 3 * count;
        list = args.Skip(first).ToArray();
        var rules = list.Skip(2).ToHashSet(StringComparer.Ordinal);
        for (var index = 1; index < first; index += 3)
        {
            var token = args[index];
            var key = $"proxy|{token}";
            if (string.IsNullOrWhiteSpace(token) || !rules.Contains(key))
            {
                return false;
            }

            var primaryName = args[index + 1];
            var fallbackName = args[index + 2];
            var target = RuleTarget.Parse(primaryName);
            var fallback = RuleTarget.Parse(fallbackName);
            var route = new RuleRoute(target, fallback);
            if (!edits.TryAdd(token, route))
            {
                return false;
            }
        }

        return true;
    }
}
