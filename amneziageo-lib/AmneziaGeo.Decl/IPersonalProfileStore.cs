namespace AmneziaGeo.Decl;

public interface IPersonalProfileStore
{
    Task WithdrawConfigAsync(string name, CancellationToken ct);
}
