#if DEBUG
using System.Security.Cryptography;
using System.Text;

namespace AmneziaGeo.Decl;

public sealed class XrayHelloTarget : IHelloTarget
{
    private readonly string _mark;

    /// <summary>
    /// ctor
    /// </summary>
    internal XrayHelloTarget(string path, string link)
    {
        Path = path;
        Fingerprint = Digest(link);
        var binding = $"xray:{path}:{Fingerprint}";
        _mark = Digest(binding);
    }

    public string Path { get; }

    public string Fingerprint { get; }

    public string Mark() => _mark;

    public override string ToString() => "Xray";

    private static string Digest(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var digest = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(digest);
    }
}
#endif
