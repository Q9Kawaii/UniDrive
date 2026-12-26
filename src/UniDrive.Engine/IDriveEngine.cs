using UniDrive.Core;

namespace UniDrive.Engine;

public enum AccountState { Connecting, Indexing, Synced, Error, SignedOut }

public sealed record AccountStatus(
    Account Account, AccountState State, string? Message, DateTimeOffset? LastSync, long ItemCount);

public enum TransferDirection { Download, Upload }

public sealed record TransferInfo(
    Guid Id, string AccountId, string FileName, TransferDirection Direction,
    long BytesDone, long BytesTotal, DateTimeOffset Started);

/// <summary>User settings, persisted to AppPaths.Config as JSON.</summary>
public sealed class EngineSettings
{
    public string DriveLetter { get; set; } = "U:";
    public long CacheMaxBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    public int PollSeconds { get; set; } = 30;
    public bool StartWithWindows { get; set; } = true;
    public EngineSettings Clone() => (EngineSettings)MemberwiseClone();
}

/// <summary>
/// Everything the tray app needs. One instance per process. Events may fire on background threads.
/// </summary>
public interface IDriveEngine : IAsyncDisposable
{
    EngineSettings Settings { get; }
    bool IsMounted { get; }
    string? MountError { get; }
    IReadOnlyList<AccountStatus> Accounts { get; }
    IReadOnlyList<TransferInfo> ActiveTransfers { get; }
    long CacheUsedBytes { get; }

    /// <summary>Raised on any change to accounts, transfers, mount state or settings.</summary>
    event Action? StateChanged;

    /// <summary>Load settings and accounts, mount the drive (even with zero accounts), start background sync.</summary>
    Task StartAsync(CancellationToken ct);
    Task StopAsync();

    /// <summary>Open the browser sign-in; on success the account appears as a new folder immediately.</summary>
    Task<Account> AddGoogleAccountAsync(CancellationToken ct);
    Task RemoveAccountAsync(string accountId);

    /// <summary>Persist settings; remount if the drive letter changed; resize cache; update Run-at-startup.</summary>
    Task ApplySettingsAsync(EngineSettings settings);
    Task ClearCacheAsync();
    void OpenInExplorer(string? accountId = null);
}
