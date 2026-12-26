using System.Reflection;
using System.Text.Json;

namespace UniDrive.Providers.Google;

/// <summary>
/// The app's Google OAuth client. Normally embedded at build time (app-credentials.props),
/// so end users never deal with it. A google_client.json in the data folder overrides it.
/// </summary>
public sealed record GoogleClientConfig(string ClientId, string ClientSecret)
{
    public static string OverridePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UniDrive", "google_client.json");

    public static bool IsAvailable => TryLoad() is not null;

    public static GoogleClientConfig Load() =>
        TryLoad() ?? throw new InvalidOperationException(
            "This build has no Google OAuth client. Developers: copy app-credentials.example.props " +
            "to app-credentials.props, fill it in and rebuild.");

    public static GoogleClientConfig? TryLoad() => FromFile(OverridePath) ?? FromAssembly();

    private static GoogleClientConfig? FromAssembly()
    {
        var meta = typeof(GoogleClientConfig).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .ToDictionary(a => a.Key, a => a.Value);
        meta.TryGetValue("GoogleClientId", out var id);
        meta.TryGetValue("GoogleClientSecret", out var secret);
        return string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret) ? null : new(id!, secret!);
    }

    private static GoogleClientConfig? FromFile(string path)
    {
        if (!File.Exists(path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("installed", out var inst))
            root = inst;
        var id = Get(root, "client_id");
        var secret = Get(root, "client_secret");
        return string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret) ? null : new(id!, secret!);
    }

    private static string? Get(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
