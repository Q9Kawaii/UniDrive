using System.Security.Cryptography;
using System.Text;

namespace UniDrive.Core;

public sealed class DpapiTokenStore : ITokenStore
{
    private static readonly byte[] Entropy = { 0x55, 0x6e, 0x69, 0x44, 0x72, 0x69, 0x76, 0x65, 0x2d, 0x74, 0x6f, 0x6b, 0x65, 0x6e, 0x73, 0x21, 0x9a, 0x31, 0xc7, 0x04 };
    private readonly string _dir;

    public DpapiTokenStore(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
    }

    private string PathFor(string accountId)
    {
        var sb = new StringBuilder();
        foreach (var ch in accountId)
            sb.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.' ? ch : '_');
        var name = sb.ToString().Trim('.');
        if (name.Length == 0) name = "_";
        if (name.Length > 120) name = name[..120];
        return Path.Combine(_dir, name + ".bin");
    }

    public async Task SaveAsync(string accountId, string json, CancellationToken ct = default)
    {
        var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser);
        var path = PathFor(accountId);
        var tmp = path + ".tmp";
        await File.WriteAllBytesAsync(tmp, enc, ct).ConfigureAwait(false);
        File.Move(tmp, path, true);
    }

    public async Task<string?> LoadAsync(string accountId, CancellationToken ct = default)
    {
        var path = PathFor(accountId);
        if (!File.Exists(path)) return null;
        var enc = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(enc, Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public Task DeleteAsync(string accountId, CancellationToken ct = default)
    {
        var path = PathFor(accountId);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }
}
