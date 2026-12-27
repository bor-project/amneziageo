using System.Security.Cryptography;
using System.Text;

namespace AmneziaGeo.Dal;

/// <summary>
/// Защищает секреты отдельным ключом хранилища установки.
/// </summary>
internal sealed class PrivateValues
{
    internal const string Prefix = "ag-protected:1:";
    private readonly Lazy<byte[]> _key;
    private readonly string _keyPath;

    /// <summary>
    /// ctor
    /// </summary>
    internal PrivateValues(string databasePath)
    {
        _keyPath = databasePath + ".secrets";
        _key = new Lazy<byte[]>(() => ReadOrCreateKey(_keyPath));
    }

    internal string Seal(string value)
    {
        if (value.Length == 0)
        {
            return value;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            using var aes = new AesGcm(_key.Value, 16);
            var result = new byte[28 + bytes.Length];
            var nonce = result.AsSpan(0, 12);
            var tag = result.AsSpan(12, 16);
            var data = result.AsSpan(28);
            RandomNumberGenerator.Fill(nonce);
            aes.Encrypt(nonce, bytes, data, tag);
            var encoded = Convert.ToBase64String(result);
            return Prefix + encoded;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal string Open(string value)
    {
        if (!value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return value;
        }

        if (!_key.IsValueCreated && !File.Exists(_keyPath))
        {
            throw new InvalidDataException("Missing storage key.");
        }

        var encoded = value[Prefix.Length..];
        var bytes = Convert.FromBase64String(encoded);
        if (bytes.Length < 28)
        {
            throw new InvalidDataException("Invalid protected value.");
        }

        var plain = new byte[bytes.Length - 28];
        try
        {
            using var aes = new AesGcm(_key.Value, 16);
            var nonce = bytes.AsSpan(0, 12);
            var tag = bytes.AsSpan(12, 16);
            var data = bytes.AsSpan(28);
            aes.Decrypt(nonce, data, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] ReadOrCreateKey(string keyPath)
    {
        if (!File.Exists(keyPath))
        {
            var temp = $"{keyPath}.{Guid.NewGuid():N}";
            var options = new FileStreamOptions
            {
                Access = FileAccess.Write,
                Mode = FileMode.CreateNew,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            try
            {
                var key = RandomNumberGenerator.GetBytes(32);
                using (var output = new FileStream(temp, options))
                {
                    output.Write(key);
                    output.Flush(true);
                }

                CryptographicOperations.ZeroMemory(key);
                File.Move(temp, keyPath);
            }
            catch (IOException ex) when (File.Exists(keyPath))
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                File.Delete(temp);
            }
        }

        var bytes = File.ReadAllBytes(keyPath);
        if (bytes.Length != 32)
        {
            throw new InvalidDataException("Invalid storage key.");
        }

        return bytes;
    }
}
