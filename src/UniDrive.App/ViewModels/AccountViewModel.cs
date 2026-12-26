using UniDrive.App.Infrastructure;
using UniDrive.Core;
using UniDrive.Engine;

namespace UniDrive.App.ViewModels;

public sealed class AccountViewModel : ObservableObject
{
    private AccountStatus _status;
    private bool _isRemoving;

    public AccountViewModel(MainViewModel main, AccountStatus status)
    {
        _status = status;
        OpenFolderCommand = new RelayCommand(() => main.OpenFolder(Id), () => main.IsMounted && !IsRemoving);
        RemoveCommand = new RelayCommand(() => _ = main.RemoveAsync(this), () => !IsRemoving);
        SignInCommand = main.AddAccountCommand;
    }

    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand SignInCommand { get; }

    public string Id => _status.Account.Id;
    public AccountState State => _status.State;
    public string Email => _status.Account.Email;
    public string DisplayName => _status.Account.DisplayName;
    public string Provider => _status.Account.Kind == ProviderKind.OneDrive ? "OneDrive" : "Google Drive";

    public string StateText => State switch
    {
        AccountState.Connecting => "Connecting",
        AccountState.Indexing => "Indexing",
        AccountState.Synced => "Synced",
        AccountState.Error => "Error",
        _ => "Signed out",
    };

    public string Details
    {
        get
        {
            var synced = _status.LastSync is { } last ? "Last synced " + Format.Ago(last) : "Not synced yet";
            return $"{synced}  ·  {Format.Plural(_status.ItemCount, "item")}";
        }
    }

    public string? Message => _status.Message;
    public bool HasMessage => !string.IsNullOrWhiteSpace(_status.Message);
    public bool NeedsSignIn => State is AccountState.SignedOut or AccountState.Error;
    public bool IsBusy => State is AccountState.Connecting or AccountState.Indexing;

    public bool IsRemoving
    {
        get => _isRemoving;
        set => Set(ref _isRemoving, value);
    }

    public void Update(AccountStatus status)
    {
        if (_status == status) return;
        _status = status;
        Raise(null);
    }

    /// <summary>Re-evaluate the "x min ago" text.</summary>
    public void Tick() => Raise(nameof(Details));
}
