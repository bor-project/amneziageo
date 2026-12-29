using AmneziaGeo.Decl;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal;

public sealed partial class SqliteStateStore : IPersonalAdoptionStore
{
    public async Task<bool> AdoptAsync(
        Subscription destination,
        IReadOnlyList<PersonalAdoption> adoptions,
        CancellationToken ct)
    {
        if (destination.Personal is not { State: "allowed" } || adoptions.Count == 0)
        {
            return false;
        }

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            var transaction = connection.BeginTransaction();
            await using (transaction.ConfigureAwait(false))
            {
                var sources = await ReadSubscriptionsAsync(connection, transaction, ct).ConfigureAwait(false);
                var members = await ReadMembersAsync(connection, transaction, null, ct).ConfigureAwait(false);
                if (!CanAdopt(destination, adoptions, sources, members))
                {
                    return false;
                }

                foreach (var row in adoptions)
                {
                    var check = connection.CreateCommand();
                    await using (check.ConfigureAwait(false))
                    {
                        check.Transaction = transaction;
                        check.CommandText = "SELECT text FROM configs WHERE name = $name;";
                        check.Parameters.AddWithValue("$name", row.Target.ConfigName);
                        if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is string saved)
                        {
                            var text = _privateValues.Open(saved);
                            if (ConfigurationRevision.Of(text) != row.Target.Profile!.AppliedHash)
                            {
                                return false;
                            }
                        }
                    }
                }

                var previous = adoptions.Select(row => row.Previous).OfType<Subscription>().Distinct();
                foreach (var source in previous)
                {
                    var remove = connection.CreateCommand();
                    await using (remove.ConfigureAwait(false))
                    {
                        remove.Transaction = transaction;
                        remove.CommandText = """
                            DELETE FROM subscription_configs WHERE subscription = $name;
                            DELETE FROM subscriptions WHERE name = $name;
                            """;
                        remove.Parameters.AddWithValue("$name", source.Name);
                        await remove.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                foreach (var row in adoptions)
                {
                    await WriteMemberAsync(connection, transaction, row.Target, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        SubscriptionsChanged?.Invoke();
        return true;
    }

    private static bool CanAdopt(
        Subscription destination,
        IReadOnlyList<PersonalAdoption> adoptions,
        IReadOnlyList<Subscription> sources,
        IReadOnlyList<SubscriptionMember> members)
    {
        if (!sources.Contains(destination))
        {
            return false;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = members.Where(row => row.Subscription == destination.Name)
            .Select(row => row.Remark).ToHashSet(StringComparer.Ordinal);
        var old = new HashSet<string>(StringComparer.Ordinal);
        var expected = new HashSet<SubscriptionMember>();
        foreach (var row in adoptions)
        {
            var target = row.Target;
            if (target.Subscription != destination.Name || !target.Present || target.Profile?.Personal is null
                || !names.Add(target.ConfigName) || target.Remark != target.MemberId || !ids.Add(target.Remark))
            {
                return false;
            }

            if (row.Previous is null && row.Original is null)
            {
                continue;
            }

            if (row.Previous is not { Personal: null } source || !sources.Contains(source)
                || row.Original is not { Present: true } original || original.Subscription != source.Name
                || original.ConfigName != target.ConfigName || !expected.Add(original))
            {
                return false;
            }

            old.Add(source.Name);
        }

        var affected = members.Where(row => old.Contains(row.Subscription) || names.Contains(row.ConfigName));
        return expected.SetEquals(affected);
    }
}
