using System.Text.Json;

namespace UniDrive.Providers.Google;

public sealed record GoogleClientConfig(string ClientId, string ClientSecret)
{
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UniDrive", "google_client.json");

    public static GoogleClientConfig Load()
    {
        var path = FilePath;
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"Google OAuth client file not found. Create a 'Desktop app' OAuth client in Google Cloud Console, " +
                $"download its JSON and save it as: {path}");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("installed", out var inst))
            root = inst;

        var id = Get(root, "client_id");
        var secret = Get(root, "client_secret");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret))
            throw new InvalidDataException($"'{path}' must contain client_id and client_secret.");
        return new GoogleClientConfig(id, secret);
    }

    private static string? Get(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
