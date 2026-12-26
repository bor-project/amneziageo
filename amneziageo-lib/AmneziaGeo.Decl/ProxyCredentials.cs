using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AmneziaGeo.Decl;

/// <summary>
/// One account the local proxy admits clients under.
/// </summary>
/// <param name="User">Name the client sends.</param>
/// <param name="Password">Password that goes with the name.</param>
public sealed record ProxyAccount(string User, string Password);

/// <summary>
/// One proxy account bound to the peer's address.
/// </summary>
/// <param name="Address">The source address of the connection.</param>
/// <param name="Password">The optional password for this address.</param>
public sealed record ProxyIpAccount(IPAddress Address, string Password);

/// <summary>
/// Reads and writes named and address-bound proxy accounts.
/// </summary>
public static class ProxyCredentials
{
    private const string IpPrefix = "@ip ";

    /// <summary>
    /// Reads the accounts off the stored text.
    /// </summary>
    public static IReadOnlyList<ProxyAccount> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var accounts = new List<ProxyAccount>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            accounts.Add(new ProxyAccount(line[..colon], line[(colon + 1)..]));
        }

        return accounts;
    }

    /// <summary>
    /// Reads the address-bound accounts.
    /// </summary>
    public static IReadOnlyDictionary<IPAddress, ProxyIpAccount> ParseIpAccounts(string? text)
    {
        var accounts = new Dictionary<IPAddress, ProxyIpAccount>();
        foreach (var raw in (text ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(IpPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var encoded = line.AsSpan(IpPrefix.Length);
            var buffer = new byte[encoded.Length];
            if (!Convert.TryFromBase64Chars(encoded, buffer, out var length))
            {
                continue;
            }

            var entry = Encoding.UTF8.GetString(buffer, 0, length);
            var separator = entry.IndexOf('\t');
            if (separator <= 0)
            {
                continue;
            }

            var address = entry[..separator];
            var password = entry[(separator + 1)..];
            if (TryIpAccount(address, password, out var account)
                && (!accounts.TryGetValue(account.Address, out var previous) || previous.Password.Length == 0))
            {
                accounts[account.Address] = account;
            }
        }

        return accounts;
    }

    /// <summary>
    /// Validates an exact address and a password that fits the proxy protocols.
    /// </summary>
    public static bool TryIpAccount(string? address, string? password, out ProxyIpAccount account)
    {
        var value = address?.Trim() ?? string.Empty;
        var secret = password ?? string.Empty;
        if (!IPAddress.TryParse(value, out var ip)
            || (ip.AddressFamily == AddressFamily.InterNetwork && value != ip.ToString())
            || value.Contains('%')
            || Encoding.UTF8.GetByteCount(secret) > byte.MaxValue)
        {
            account = default!;
            return false;
        }

        var canonical = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        account = new ProxyIpAccount(canonical, secret);
        return true;
    }

    /// <summary>
    /// Writes the accounts as the stored text, leaving out the nameless ones.
    /// </summary>
    public static string Compose(IEnumerable<ProxyAccount> accounts)
    {
        return Compose(accounts, []);
    }

    /// <summary>
    /// Writes the named and address-bound accounts.
    /// </summary>
    public static string Compose(IEnumerable<ProxyAccount> accounts, IEnumerable<ProxyIpAccount> ipAccounts)
    {
        var lines = new List<string>();
        foreach (var account in accounts)
        {
            var user = Clean(account.User, ':');
            if (user.Length == 0)
            {
                continue;
            }

            lines.Add($"{user}:{Clean(account.Password)}");
        }

        foreach (var account in ipAccounts)
        {
            var bytes = Encoding.UTF8.GetBytes($"{account.Address}\t{account.Password}");
            var encoded = Convert.ToBase64String(bytes);
            lines.Add(IpPrefix + encoded);
        }

        return string.Join('\n', lines);
    }

    private static string Clean(string value, char extra = '\0')
    {
        return new string([.. value.Where(c => c != '\n' && c != '\r' && c != extra)]).Trim();
    }
}
