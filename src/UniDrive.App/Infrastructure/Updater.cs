using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace UniDrive.App.Infrastructure;

internal sealed record UpdateInfo(Version Version, string DownloadUrl, long Size, string Notes);

/// <summary>Finds newer releases on GitHub and swaps the running exe for the downloaded one.</summary>
internal static class Updater
{
    public const string UpdatedArgument = "--updated";
    public const string ReleasesPage = "https://github.com/Q9Kawaii/UniDrive/releases/latest";

    private const string LatestApi = "https://api.github.com/repos/Q9Kawaii/UniDrive/releases/latest";
    private const string AssetName = "UniDrive.exe";

    /// <summary>The newer release, or null if this copy is up to date.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestApi);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, ct);
        // GitHub answers 404 while nothing has been released yet.
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var release = json.RootElement;
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest)
            || !Version.TryParse(AppVersion.Current, out var current)
            || Normalize(latest) <= Normalize(current))
            return null;

        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != AssetName) continue;
            var notes = release.TryGetProperty("body", out var body) ? body.GetString() : null;
            return new UpdateInfo(Normalize(latest), asset.GetProperty("browser_download_url").GetString()!,
                asset.GetProperty("size").GetInt64(), notes?.Trim() ?? "");
        }
        return null;
    }

    /// <summary>Downloads the new exe beside the running one and puts it in its place.</summary>
    public static async Task DownloadAndSwapAsync(UpdateInfo update, IProgress<double> progress, CancellationToken ct)
    {
        var exe = Environment.ProcessPath!;
        var folder = Path.GetDirectoryName(exe)!;
        var download = Path.Combine(folder, AssetName + ".new");
        var previous = exe + ".old";
        try
        {
            await DownloadAsync(update.DownloadUrl, download, update.Size, progress, ct);
            var size = new FileInfo(download).Length;
            if (size != update.Size)
                throw new IOException($"The download is {size} bytes, expected {update.Size}.");

            // Windows won't overwrite a running exe, but it does allow renaming it.
            File.Delete(previous);
            File.Move(exe, previous);
            try
            {
                File.Move(download, exe);
            }
            catch
            {
                File.Move(previous, exe);
                throw;
            }
        }
        finally
        {
            TryDelete(download);
        }
    }

    public static async Task DownloadAsync(string url, string path, long expectedSize,
        IProgress<double> progress, CancellationToken ct)
    {
        using var client = CreateClient();
        // Give up on a stalled connection without limiting how long a slow download may take.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var patience = TimeSpan.FromSeconds(60);
        stall.CancelAfter(patience);

        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? expectedSize;

        await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
        await using var target = File.Create(path);
        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, stall.Token)) > 0)
        {
            stall.CancelAfter(patience);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            progress.Report(total > 0 ? Math.Min(1, done / (double)total) : -1);
        }
    }

    public static void StartUpdated() =>
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, UpdatedArgument) { UseShellExecute = false })?.Dispose();

    /// <summary>Removes the exe left behind by the last update, once the old process has let go of it.</summary>
    public static async Task DeleteLeftoversAsync()
    {
        var previous = Environment.ProcessPath + ".old";
        for (var attempt = 0; attempt < 10 && !TryDelete(previous); attempt++)
            await Task.Delay(TimeSpan.FromSeconds(1));
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("UniDrive/" + AppVersion.Current);
        return client;
    }
}
