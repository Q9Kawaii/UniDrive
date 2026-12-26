using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using UniDrive.App.Infrastructure;
using UniDrive.App.Views;
using UniDrive.Engine;

namespace UniDrive.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    public const int AccountsPage = 0;
    public const int ActivityPage = 1;
    public const int SettingsPage = 2;

    private readonly IDriveEngine _engine;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _coalesce;
    private readonly Dictionary<string, AccountState> _knownStates = [];
    private readonly HashSet<string> _awaitingFirstSync = [];
    private readonly Dictionary<string, DateTime> _lastErrorNotice = [];
    private int _changePending;
    private CancellationTokenSource? _signIn;
    private bool _started;
    private bool _startFailed;
    private bool _disposed;
    private int _selectedPage;
    private string? _error;

    public MainViewModel(IDriveEngine engine, Dispatcher dispatcher)
    {
        _engine = engine;
        _dispatcher = dispatcher;
        Settings = new SettingsViewModel(engine);

        AddAccountCommand = new RelayCommand(() => _ = AddAccountAsync(), () => _started && !IsSigningIn);
        CancelSignInCommand = new RelayCommand(() => _signIn?.Cancel());
        OpenDriveCommand = new RelayCommand(OpenDrive, () => IsMounted);
        DismissErrorCommand = new RelayCommand(() => Error = null);

        // Engine events can arrive many times a second; redraw at most every 150 ms.
        _coalesce = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
        _coalesce.Tick += (_, _) =>
        {
            _coalesce.Stop();
            Interlocked.Exchange(ref _changePending, 0);
            Refresh();
        };
        _clock = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => Tick();
        _clock.Start();

        engine.StateChanged += OnEngineStateChanged;
    }

    public event Action? Refreshed;
    public event Action<string, string, bool>? Notification;

    public Window? Owner { get; set; }
    public SettingsViewModel Settings { get; }
    public ObservableCollection<AccountViewModel> Accounts { get; } = [];
    public ObservableCollection<TransferViewModel> Transfers { get; } = [];

    public RelayCommand AddAccountCommand { get; }
    public RelayCommand CancelSignInCommand { get; }
    public RelayCommand OpenDriveCommand { get; }
    public RelayCommand DismissErrorCommand { get; }

    public int SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (Set(ref _selectedPage, value) && value == SettingsPage && _started) Settings.Reload();
        }
    }

    public string? Error
    {
        get => _error;
        private set { if (Set(ref _error, value)) Raise(nameof(HasError)); }
    }

    public bool HasError => !string.IsNullOrEmpty(Error);
    public bool IsSigningIn => _signIn is not null;
    public bool HasAccounts => Accounts.Count > 0;
    public bool HasNoAccounts => Accounts.Count == 0;
    public bool HasNoTransfers => Transfers.Count == 0;
    public bool IsMounted => _started && _engine.IsMounted;
    public bool HasDriveProblem => _startFailed || (_started && !_engine.IsMounted);

    public string DriveStatus
    {
        get
        {
            if (_startFailed) return "UniDrive couldn't start your drive";
            if (!_started) return "Starting your drive…";
            var letter = _engine.Settings.DriveLetter.TrimEnd('\\');
            if (_engine.IsMounted) return $"Drive {letter} is ready";
            return _engine.MountError is { Length: > 0 } error
                ? $"Drive {letter} couldn't be opened: {error}"
                : $"Drive {letter} is not available";
        }
    }

    public string TraySummary
    {
        get
        {
            if (!IsMounted) return AppVersion.Title + " - " + DriveStatus;
            var problems = Accounts.Count(a => a.NeedsSignIn || a.State == AccountState.Error);
            if (problems > 0) return $"{AppVersion.Title} - {Format.Plural(problems, "account")} need attention";
            if (Transfers.Count > 0) return $"{AppVersion.Title} - transferring {Format.Plural(Transfers.Count, "file")}";
            if (Accounts.Any(a => a.IsBusy)) return AppVersion.Title + " - getting your files ready";
            return AppVersion.Title + " - " + (Accounts.Count == 0 ? "add an account to get started" : DriveStatus);
        }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            await Task.Run(() => _engine.StartAsync(ct), ct);
            _started = true;
            await _dispatcher.InvokeAsync(Settings.MarkReady);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Error("Starting the drive failed", ex);
            _startFailed = true;
            Error = "UniDrive couldn't start: " + ex.Message;
            Notification?.Invoke("UniDrive couldn't start", ex.Message, true);
        }
        Refresh();
    }

    public void ReportError(string message) => Error = message;

    public void OpenDrive() => Open(null);

    public void OpenFolder(string accountId) => Open(accountId);

    private void Open(string? accountId)
    {
        try
        {
            _engine.OpenInExplorer(accountId);
        }
        catch (Exception ex)
        {
            Log.Error("Opening File Explorer failed", ex);
            Error = "Couldn't open File Explorer: " + ex.Message;
        }
    }

    public async Task RemoveAsync(AccountViewModel account)
    {
        var confirmed = MessageDialog.Confirm(Owner,
            "Remove this account?",
            $"{account.Email} will be disconnected and its folder will disappear from your drive.\n\n" +
            $"Your files in {account.Provider} are NOT deleted. You can add the account again at any time.",
            "Remove account");
        if (!confirmed) return;

        account.IsRemoving = true;
        try
        {
            await Task.Run(() => _engine.RemoveAccountAsync(account.Id));
        }
        catch (Exception ex)
        {
            Log.Error("Removing an account failed", ex);
            Error = "Couldn't remove the account: " + ex.Message;
        }
        finally
        {
            account.IsRemoving = false;
            Refresh();
        }
    }

    private async Task AddAccountAsync()
    {
        var cancel = new CancellationTokenSource();
        _signIn = cancel;
        Error = null;
        RaiseSignIn();
        try
        {
            // WaitAsync lets the Cancel button respond even while the browser is still open.
            var account = await Task.Run(() => _engine.AddGoogleAccountAsync(cancel.Token)).WaitAsync(cancel.Token);
            // The account may have finished indexing before this line runs.
            if (_knownStates.GetValueOrDefault(account.Id, AccountState.Connecting) != AccountState.Synced)
                _awaitingFirstSync.Add(account.Id);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("Sign-in failed", ex);
            Error = "Sign-in didn't work: " + ex.Message;
        }
        finally
        {
            _signIn = null;
            cancel.Dispose();
            RaiseSignIn();
            Refresh();
        }
    }

    private void RaiseSignIn()
    {
        Raise(nameof(IsSigningIn));
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnEngineStateChanged()
    {
        if (Interlocked.Exchange(ref _changePending, 1) == 0)
            _dispatcher.BeginInvoke(_coalesce.Start);
    }

    private void Tick()
    {
        foreach (var account in Accounts) account.Tick();
        foreach (var transfer in Transfers) transfer.Tick();
    }

    private void Refresh()
    {
        if (!_dispatcher.CheckAccess()) { _dispatcher.BeginInvoke(Refresh); return; }
        if (_disposed) return;
        try
        {
            SyncAccounts(_engine.Accounts);
            SyncTransfers(_engine.ActiveTransfers);
            Settings.Refresh();
        }
        catch (Exception ex)
        {
            Log.Error("Refreshing the window failed", ex);
        }

        Raise(nameof(HasAccounts));
        Raise(nameof(HasNoAccounts));
        Raise(nameof(HasNoTransfers));
        Raise(nameof(IsMounted));
        Raise(nameof(HasDriveProblem));
        Raise(nameof(DriveStatus));
        CommandManager.InvalidateRequerySuggested();
        Refreshed?.Invoke();
    }

    private void SyncAccounts(IReadOnlyList<AccountStatus> statuses)
    {
        var ids = statuses.Select(s => s.Account.Id).ToHashSet();
        for (var i = Accounts.Count - 1; i >= 0; i--)
        {
            var id = Accounts[i].Id;
            if (ids.Contains(id)) continue;
            Accounts.RemoveAt(i);
            _knownStates.Remove(id);
            _awaitingFirstSync.Remove(id);
        }

        foreach (var status in statuses)
        {
            var existing = Accounts.FirstOrDefault(a => a.Id == status.Account.Id);
            if (existing is null) Accounts.Add(new AccountViewModel(this, status));
            else existing.Update(status);
            Announce(status);
        }
    }

    private void Announce(AccountStatus status)
    {
        var id = status.Account.Id;
        var seen = _knownStates.TryGetValue(id, out var previous);
        _knownStates[id] = status.State;
        if (status.State == AccountState.Indexing) _awaitingFirstSync.Add(id);
        if (seen && previous == status.State) return;

        switch (status.State)
        {
            case AccountState.Synced when _awaitingFirstSync.Remove(id):
                Notification?.Invoke("Your files are ready",
                    $"{status.Account.Email} is now available in your drive.", false);
                break;
            // A flaky connection can flip in and out of Error; don't repeat the balloon each time.
            case AccountState.Error when DateTime.UtcNow - _lastErrorNotice.GetValueOrDefault(id) > TimeSpan.FromMinutes(30):
                _lastErrorNotice[id] = DateTime.UtcNow;
                Notification?.Invoke("There's a problem with an account",
                    $"{status.Account.Email}: {status.Message ?? "open UniDrive for details."}", true);
                break;
            case AccountState.SignedOut:
                Notification?.Invoke("Please sign in again",
                    $"{status.Account.Email} has been signed out.", true);
                break;
        }
    }

    private void SyncTransfers(IReadOnlyList<TransferInfo> transfers)
    {
        var ids = transfers.Select(t => t.Id).ToHashSet();
        for (var i = Transfers.Count - 1; i >= 0; i--)
            if (!ids.Contains(Transfers[i].Id)) Transfers.RemoveAt(i);

        var existing = Transfers.ToDictionary(t => t.Id);
        foreach (var info in transfers)
        {
            var email = Accounts.FirstOrDefault(a => a.Id == info.AccountId)?.Email ?? "";
            if (existing.TryGetValue(info.Id, out var item)) item.Update(info, email);
            else Transfers.Add(new TransferViewModel(info, email));
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _engine.StateChanged -= OnEngineStateChanged;
        _clock.Stop();
        _coalesce.Stop();
        _signIn?.Cancel();
    }
}
