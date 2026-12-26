using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using UniDrive.App.Infrastructure;
using UniDrive.Engine;

namespace UniDrive.App.ViewModels;

public sealed record CacheOption(long Bytes)
{
    public override string ToString() => Format.Size(Bytes);
}

public sealed class SettingsViewModel : ObservableObject
{
    private static readonly int[] CacheChoicesGb = [2, 5, 10, 20, 50];
    private const string GitHubUrl = "https://github.com/Q9Kawaii/UniDrive";
    private const string PrivacyUrl = "https://q9kawaii.github.io/UniDrive/privacy.html";

    private readonly IDriveEngine _engine;
    private string? _driveLetter;
    private CacheOption? _cache;
    private bool _startWithWindows;
    private bool _dirty;
    private bool _loading;
    private bool _busy;
    private bool _ready;
    private string _cacheUsed = "";
    private string _status = "";
    private string? _mountError;

    public SettingsViewModel(IDriveEngine engine)
    {
        _engine = engine;
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => _ready && !_busy && _dirty);
        ClearCacheCommand = new RelayCommand(() => _ = ClearCacheAsync(), () => _ready && !_busy);
        CheckForUpdatesCommand = new RelayCommand(() => CheckForUpdatesRequested?.Invoke());
        OpenGitHubCommand = new RelayCommand(() => OpenLink(GitHubUrl));
        OpenPrivacyCommand = new RelayCommand(() => OpenLink(PrivacyUrl));
    }

    public ObservableCollection<string> DriveLetters { get; } = [];
    public ObservableCollection<CacheOption> CacheOptions { get; } = [];
    public RelayCommand SaveCommand { get; }
    public RelayCommand ClearCacheCommand { get; }

    public string VersionText => "Version " + AppVersion.Current;
    public RelayCommand CheckForUpdatesCommand { get; }
    public event Action? CheckForUpdatesRequested;
    public RelayCommand OpenGitHubCommand { get; }
    public RelayCommand OpenPrivacyCommand { get; }

    public string? DriveLetter
    {
        get => _driveLetter;
        set { if (Set(ref _driveLetter, value)) Edited(); }
    }

    public CacheOption? Cache
    {
        get => _cache;
        set { if (Set(ref _cache, value)) Edited(); }
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set { if (Set(ref _startWithWindows, value)) Edited(); }
    }

    public string CacheUsed { get => _cacheUsed; private set => Set(ref _cacheUsed, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }

    public string? MountError
    {
        get => _mountError;
        private set { if (Set(ref _mountError, value)) Raise(nameof(HasMountError)); }
    }

    public bool HasMountError => !string.IsNullOrWhiteSpace(MountError);

    /// <summary>Called once the engine has loaded its saved settings.</summary>
    public void MarkReady()
    {
        _ready = true;
        Reload();
    }

    public void Refresh()
    {
        MountError = _engine.MountError;
        CacheUsed = "Used: " + Format.Size(_engine.CacheUsedBytes);
        if (_ready && !_dirty && !_busy) Reload();
    }

    /// <summary>Show the saved settings, discarding nothing the user is in the middle of changing.</summary>
    public void Reload()
    {
        if (_dirty) return;
        _loading = true;
        try
        {
            var settings = _engine.Settings;
            var letter = Normalize(settings.DriveLetter);
            RefreshDriveLetters(letter);
            DriveLetter = letter;

            var sizes = CacheChoicesGb.Select(gb => (long)gb << 30).Append(settings.CacheMaxBytes)
                .Distinct().Order().Select(bytes => new CacheOption(bytes)).ToList();
            if (!sizes.SequenceEqual(CacheOptions))
            {
                CacheOptions.Clear();
                foreach (var option in sizes) CacheOptions.Add(option);
            }
            Cache = new CacheOption(settings.CacheMaxBytes);
            StartWithWindows = settings.StartWithWindows;
        }
        finally
        {
            _loading = false;
        }
    }

    private void RefreshDriveLetters(string current)
    {
        var used = DriveInfo.GetDrives().Select(d => Normalize(d.Name)).ToHashSet();
        var letters = Enumerable.Range('D', 'Z' - 'D' + 1)
            .Select(c => $"{(char)c}:")
            .Where(l => l == current || !used.Contains(l))
            .ToList();
        if (letters.SequenceEqual(DriveLetters)) return;

        // Change the list in place so the selected letter is not lost.
        for (var i = DriveLetters.Count - 1; i >= 0; i--)
            if (!letters.Contains(DriveLetters[i])) DriveLetters.RemoveAt(i);
        for (var i = 0; i < letters.Count; i++)
            if (i >= DriveLetters.Count || DriveLetters[i] != letters[i]) DriveLetters.Insert(i, letters[i]);
    }

    private static string Normalize(string letter) =>
        letter.Length == 0 ? letter : char.ToUpperInvariant(letter[0]) + ":";

    private void OpenLink(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("Opening a link failed", ex);
            Status = "Couldn't open your browser. The address is " + url;
        }
    }

    private void Edited()
    {
        if (_loading) return;
        _dirty = true;
        Status = "";
    }

    private async Task SaveAsync()
    {
        _busy = true;
        Status = "Saving…";
        try
        {
            var settings = _engine.Settings.Clone();
            if (DriveLetter is not null) settings.DriveLetter = DriveLetter;
            if (Cache is not null) settings.CacheMaxBytes = Cache.Bytes;
            settings.StartWithWindows = StartWithWindows;
            await Task.Run(() => _engine.ApplySettingsAsync(settings));
            _dirty = false;
            Status = _engine.MountError is null ? "Saved." : "Saved, but the drive could not be opened.";
        }
        catch (Exception ex)
        {
            Log.Error("Saving settings failed", ex);
            Status = "Couldn't save: " + ex.Message;
        }
        finally
        {
            _busy = false;
            Refresh();
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task ClearCacheAsync()
    {
        _busy = true;
        Status = "Clearing cache…";
        try
        {
            await Task.Run(_engine.ClearCacheAsync);
            Status = "Cache cleared.";
        }
        catch (Exception ex)
        {
            Log.Error("Clearing the cache failed", ex);
            Status = "Couldn't clear the cache: " + ex.Message;
        }
        finally
        {
            _busy = false;
            Refresh();
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
}
