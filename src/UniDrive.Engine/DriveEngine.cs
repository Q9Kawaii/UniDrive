using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using UniDrive.Core;
using UniDrive.Fs;
using UniDrive.Providers.Google;

namespace UniDrive.Engine;

/// <summary>
/// Owns the mounted drive, the metadata index, the block cache and one background sync per account.
/// </summary>
public sealed class DriveEngine : IDriveEngine
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "UniDrive";
    private const long MinCacheBytes = 64L * 1024 * 1024;

    private sealed class AccountRuntime
    {
        public required Account Account;
        public AccountState State = AccountState.Connecting;
        public string? Message;
        public DateTimeOffset? LastSync;
        public long ItemCount;
        public ICloudProvider? Provider;
        public CancellationTokenSource Cts = new();
        public Task Work = Task.CompletedTask;
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _sync = new();                 // guards _accounts and runtime fields
    private readonly SemaphoreSlim _ops = new(1, 1);       // serialises lifecycle operations
    private readonly Dictionary<string, AccountRuntime> _accounts = new();
    private readonly TransferTracker _transfers = new();

    private EngineSettings _settings;
    private MetadataIndex? _index;
    private BlockCache? _cache;
    private ITokenStore? _tokens;
    private GoogleClientConfig? _googleConfig;
    private DriveHost? _host;
    private string _mountedDrive = "";
    private int _progressPending;

    /// <summary>Diagnostic messages, for console hosts.</summary>
    public event Action<string>? Log;

    public event Action? StateChanged;

    /// <summary>Mount on this drive letter instead of the saved one, without persisting it.</summary>
    public string? DriveLetterOverride { get; set; }

    /// <summary>Whether this process may register itself to start with Windows.</summary>
    public bool ManageStartup { get; set; } = true;

    public DriveEngine()
    {
        AppPaths.Ensure();
        _settings = LoadSettings();
        _transfers.Changed += RaiseProgress;
    }

    public EngineSettings Settings => _settings.Clone();
    public bool IsMounted => _host != null;
    public string? MountError { get; private set; }

    public IReadOnlyList<AccountStatus> Accounts
    {
        get
        {
            lock (_sync)
                return _accounts.Values
                    .OrderBy(r => r.Account.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new AccountStatus(r.Account, r.State, r.Message, r.LastSync, r.ItemCount))
                    .ToList();
        }
    }

    public IReadOnlyList<TransferInfo> ActiveTransfers =>
        _transfers.Snapshot()
            .Select(t => new TransferInfo(t.Id, t.AccountId, t.FileName, TransferDirection.Download,
                t.BytesDone, t.BytesTotal, t.Started))
            .ToList();

    public long CacheUsedBytes => _cache?.UsedBytes ?? 0;

    // ---- lifecycle ----------------------------------------------------------------------

    public async Task StartAsync(CancellationToken ct)
    {
        await _ops.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_index != null) return;
            await Task.Run(() =>
            {
                AppPaths.Ensure();
                if (!File.Exists(AppPaths.Config)) SaveSettings(_settings);
                _index = new MetadataIndex(AppPaths.IndexDb);
                _cache = new BlockCache(AppPaths.Cache, _settings.CacheMaxBytes, _transfers);
                _tokens = new DpapiTokenStore(AppPaths.Tokens);

                lock (_sync)
                    foreach (var a in _index.GetAccounts())
                        _accounts[a.Id] = new AccountRuntime { Account = a, ItemCount = _index.CountItems(a.Id) };

                // Mount before touching any account so the drive shows up right away.
                Mount();
#if !DEBUG
                // Re-register on launch so the entry follows the installed exe; dev builds only change it from Settings.
                ApplyStartup(_settings.StartWithWindows);
#endif

                List<AccountRuntime> all;
                lock (_sync) all = _accounts.Values.ToList();
                foreach (var r in all) StartSync(r);
            }, ct).ConfigureAwait(false);
        }
        finally { _ops.Release(); }
        Raise();
    }

    public async Task StopAsync()
    {
        await _ops.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_index == null) return;
            List<AccountRuntime> all;
            lock (_sync)
            {
                all = _accounts.Values.ToList();
                _accounts.Clear();
            }
            foreach (var r in all) r.Cts.Cancel();
            try { await Task.WhenAll(all.Select(r => r.Work)).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception ex) { Write($"Stopping sync: {ex.Message}"); }

            await Task.Run(Unmount).ConfigureAwait(false);
            _index.Dispose();
            _index = null;
            _cache = null;
        }
        finally { _ops.Release(); }
        Raise();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    // ---- accounts -----------------------------------------------------------------------

    public async Task<Account> AddGoogleAccountAsync(CancellationToken ct)
    {
        EnsureStarted();
        // The sign-in waits on the browser, so it runs outside the operation lock.
        var provider = await GoogleAuth.SignInAsync(GoogleConfig(), _tokens!, ct).ConfigureAwait(false);
        var account = provider.Account;

        await _ops.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            EnsureStarted();
            AccountRuntime? old;
            lock (_sync) _accounts.TryGetValue(account.Id, out old);
            if (old != null) await StopSyncAsync(old).ConfigureAwait(false);

            _index!.UpsertAccount(account);
            var runtime = new AccountRuntime
            {
                Account = account,
                Provider = provider,
                ItemCount = _index.CountItems(account.Id),
                LastSync = old?.LastSync,
            };
            lock (_sync) _accounts[account.Id] = runtime;
            StartSync(runtime);
        }
        finally { _ops.Release(); }

        Raise();
        RefreshExplorer();
        return account;
    }

    public async Task RemoveAccountAsync(string accountId)
    {
        await _ops.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureStarted();
            AccountRuntime? runtime;
            lock (_sync) _accounts.TryGetValue(accountId, out runtime);
            // The indexer must be fully stopped first, or it could write the account back.
            if (runtime != null) await StopSyncAsync(runtime).ConfigureAwait(false);
            lock (_sync) _accounts.Remove(accountId);
            RemoveFromDrive(accountId);
            await _tokens!.DeleteAsync(accountId).ConfigureAwait(false);
            _index!.RemoveAccount(accountId);
        }
        finally { _ops.Release(); }

        Raise();
        RefreshExplorer();
    }

    private void StartSync(AccountRuntime runtime)
    {
        var ct = runtime.Cts.Token;
        runtime.Work = Task.Run(() => SyncAsync(runtime, ct));
    }

    private async Task StopSyncAsync(AccountRuntime runtime)
    {
        runtime.Cts.Cancel();
        try { await runtime.Work.ConfigureAwait(false); }
        catch (Exception ex) { Write($"[{runtime.Account.DisplayName}] {ex.Message}"); }
    }

    // Everything for one account happens here, so a failure stays with that account.
    private async Task SyncAsync(AccountRuntime runtime, CancellationToken ct)
    {
        var account = runtime.Account;
        var index = _index!;
        try
        {
            if (account.Kind != ProviderKind.GoogleDrive)
            {
                Update(runtime, AccountState.Error, "This account type is not supported yet.");
                return;
            }

            var provider = runtime.Provider;
            if (provider == null)
            {
                if (await _tokens!.LoadAsync(account.Id, ct).ConfigureAwait(false) == null)
                {
                    Update(runtime, AccountState.SignedOut, "Sign in again.");
                    return;
                }
                provider = await GoogleAuth.LoadAsync(account, GoogleConfig(), _tokens, ct).ConfigureAwait(false);
                runtime.Provider = provider;
            }
            AddToDrive(account.Id, provider);

            var indexer = new RemoteIndexer(index, provider);
            indexer.Log += message =>
            {
                Write($"[{account.DisplayName}] {message}");
                if (message.StartsWith("Index", StringComparison.Ordinal) && index.GetCursor(account.Id) == null)
                {
                    runtime.ItemCount = index.CountItems(account.Id);
                    Update(runtime, AccountState.Indexing, null);
                }
            };
            indexer.Changed += () => RefreshExplorer(account.Id);
            indexer.Succeeded += () =>
            {
                runtime.ItemCount = index.CountItems(account.Id);
                runtime.LastSync = DateTimeOffset.Now;
                Update(runtime, AccountState.Synced, null);
            };
            indexer.Failed += ex =>
            {
                if (IsSignedOut(ex))
                {
                    Update(runtime, AccountState.SignedOut, "Google access expired or was revoked. Sign in again.");
                    runtime.Cts.Cancel();
                }
                else Update(runtime, AccountState.Error, ex.Message);
            };

            await indexer.RunAsync(() => TimeSpan.FromSeconds(_settings.PollSeconds), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Write($"[{account.DisplayName}] {ex.Message}");
            Update(runtime, IsSignedOut(ex) ? AccountState.SignedOut : AccountState.Error, ex.Message);
        }
    }

    private static bool IsSignedOut(Exception ex) =>
        ex.Message.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("No refresh token", StringComparison.OrdinalIgnoreCase);

    private void Update(AccountRuntime runtime, AccountState state, string? message)
    {
        lock (_sync)
        {
            runtime.State = state;
            runtime.Message = message;
        }
        Raise();
    }

    private GoogleClientConfig GoogleConfig() => _googleConfig ??= GoogleClientConfig.Load();

    private void EnsureStarted()
    {
        if (_index == null) throw new InvalidOperationException("The drive engine has not been started.");
    }

    // ---- drive --------------------------------------------------------------------------

    // WinFsp types are only touched from NoInlining methods, so a missing install surfaces
    // as a catchable exception instead of failing the caller.
    private void Mount()
    {
        var drive = NormalizeDrive(DriveLetterOverride ?? _settings.DriveLetter);
        try
        {
            MountCore(drive);
            _mountedDrive = drive;
            MountError = null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DllNotFoundException or TypeInitializationException)
        {
            MountError = $"WinFsp is not installed or could not be loaded. Install it from https://winfsp.dev. ({ex.Message})";
        }
        catch (Exception ex)
        {
            MountError = $"Could not mount {drive}. The drive letter may be in use. ({ex.Message})";
        }
        if (MountError != null) Write(MountError);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void MountCore(string drive)
    {
        var providers = new Dictionary<string, ICloudProvider>();
        lock (_sync)
            foreach (var r in _accounts.Values)
                if (r.Provider != null) providers[r.Account.Id] = r.Provider;

        var host = new DriveHost(_index!, _cache!, providers);
        try { host.Mount(drive); }
        catch { host.Dispose(); throw; }
        lock (_sync)
        {
            _host = host;
            // Pick up providers that finished loading while the drive was mounting.
            foreach (var r in _accounts.Values)
                if (r.Provider != null) host.FileSystem.AddProvider(r.Account.Id, r.Provider);
        }
    }

    private void Unmount()
    {
        DriveHost? host;
        lock (_sync)
        {
            host = _host;
            _host = null;
        }
        if (host == null) return;
        try { UnmountCore(host); }
        catch (Exception ex) { Write($"Unmount failed: {ex.Message}"); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnmountCore(DriveHost host) => host.Unmount();

    private void AddToDrive(string accountId, ICloudProvider provider)
    {
        lock (_sync)
            if (_host != null) AddProviderCore(_host, accountId, provider);
    }

    private void RemoveFromDrive(string accountId)
    {
        lock (_sync)
            if (_host != null) RemoveProviderCore(_host, accountId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddProviderCore(DriveHost host, string accountId, ICloudProvider provider) =>
        host.FileSystem.AddProvider(accountId, provider);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RemoveProviderCore(DriveHost host, string accountId) =>
        host.FileSystem.RemoveProvider(accountId);

    private static string NormalizeDrive(string? drive)
    {
        var d = (drive ?? "").Trim().TrimEnd('\\', ':');
        return d.Length == 1 && char.IsAsciiLetter(d[0]) ? char.ToUpperInvariant(d[0]) + ":" : "U:";
    }

    public void OpenInExplorer(string? accountId = null)
    {
        if (!IsMounted) return;
        var path = _mountedDrive + "\\";
        if (accountId != null)
        {
            List<Account> accounts;
            lock (_sync) accounts = _accounts.Values.Select(r => r.Account).ToList();
            if (FolderNames.ForAccounts(accounts).TryGetValue(accountId, out var folder))
                path = "\"" + path + folder + "\"";
        }
        try { Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = false })?.Dispose(); }
        catch (Exception ex) { Write($"Could not open Explorer: {ex.Message}"); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

    // Ask Explorer to re-read a folder that changed underneath it.
    private void RefreshExplorer(string? accountId = null)
    {
        const int updateDir = 0x1000;
        const uint pathW = 0x0005;
        if (!IsMounted) return;
        try
        {
            var root = _mountedDrive + "\\";
            SHChangeNotify(updateDir, pathW, root, IntPtr.Zero);
            if (accountId == null) return;
            List<Account> accounts;
            lock (_sync) accounts = _accounts.Values.Select(r => r.Account).ToList();
            if (FolderNames.ForAccounts(accounts).TryGetValue(accountId, out var folder))
                SHChangeNotify(updateDir, pathW, root + folder, IntPtr.Zero);
        }
        catch (Exception ex) { Write($"Explorer refresh failed: {ex.Message}"); }
    }

    // ---- settings and cache -------------------------------------------------------------

    public async Task ApplySettingsAsync(EngineSettings settings)
    {
        await _ops.WaitAsync().ConfigureAwait(false);
        try
        {
            var next = Validate(settings.Clone());
            SaveSettings(next);
            _settings = next;
            await Task.Run(() =>
            {
                if (_cache != null) _cache.MaxBytes = next.CacheMaxBytes;
                var drive = NormalizeDrive(DriveLetterOverride ?? next.DriveLetter);
                if (_index != null && (!IsMounted || drive != _mountedDrive))
                {
                    Unmount();
                    Mount();
                }
                ApplyStartup(next.StartWithWindows);
            }).ConfigureAwait(false);
        }
        finally { _ops.Release(); }
        Raise();
    }

    public async Task ClearCacheAsync()
    {
        var cache = _cache;
        if (cache != null) await Task.Run(cache.Clear).ConfigureAwait(false);
        Raise();
    }

    private static EngineSettings Validate(EngineSettings s)
    {
        s.DriveLetter = NormalizeDrive(s.DriveLetter);
        s.CacheMaxBytes = Math.Max(MinCacheBytes, s.CacheMaxBytes);
        s.PollSeconds = Math.Clamp(s.PollSeconds, 5, 3600);
        return s;
    }

    private EngineSettings LoadSettings()
    {
        try
        {
            if (File.Exists(AppPaths.Config))
                return Validate(JsonSerializer.Deserialize<EngineSettings>(File.ReadAllText(AppPaths.Config)) ?? new());
            var defaults = new EngineSettings();
            SaveSettings(defaults);
            return defaults;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new EngineSettings();
        }
    }

    private static void SaveSettings(EngineSettings settings)
    {
        var tmp = AppPaths.Config + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, AppPaths.Config, true);
    }

    private void ApplyStartup(bool enabled)
    {
        if (!ManageStartup) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            var exe = Environment.ProcessPath;
            if (!enabled) key.DeleteValue(RunValue, throwOnMissingValue: false);
            else if (exe != null && !Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                key.SetValue(RunValue, $"\"{exe}\" --background");
        }
        catch (Exception ex) { Write($"Could not update the startup entry: {ex.Message}"); }
    }

    // ---- notifications ------------------------------------------------------------------

    private void Write(string message)
    {
        try { Log?.Invoke(message); } catch { }
    }

    private void Raise()
    {
        try { StateChanged?.Invoke(); }
        catch (Exception ex) { Write($"StateChanged handler failed: {ex.Message}"); }
    }

    // Transfer progress arrives far more often than anyone needs to redraw: at most 4 per second.
    private void RaiseProgress()
    {
        if (Interlocked.Exchange(ref _progressPending, 1) != 0) return;
        _ = Task.Delay(250).ContinueWith(_ =>
        {
            Interlocked.Exchange(ref _progressPending, 0);
            Raise();
        }, TaskScheduler.Default);
    }
}
