using AmneziaGeo.Decl;

namespace AmneziaGeo.Dal;

public sealed partial class SqliteStateStore : IPersonalProfileStore
{
    public async Task WithdrawConfigAsync(string name, CancellationToken ct)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var command = lease.Connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM configs WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }
}
