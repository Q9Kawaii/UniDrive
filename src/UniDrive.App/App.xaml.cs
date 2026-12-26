using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using UniDrive.App.Infrastructure;
using UniDrive.App.ViewModels;
using UniDrive.App.Views;
using UniDrive.Engine;

namespace UniDrive.App;

public partial class App : Application
{
    private SingleInstance? _instance;
    private IDriveEngine? _engine;
    private MainViewModel? _viewModel;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _quitting;
    private bool _checkingForUpdates;
    private bool _updateDialogOpen;
    private DispatcherTimer? _updateTimer;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("Unhandled exception", args.ExceptionObject as Exception);

        var background = e.Args.Contains("--background", StringComparer.OrdinalIgnoreCase);

        var updated = e.Args.Contains(Updater.UpdatedArgument, StringComparer.OrdinalIgnoreCase);

        // Just after an update the previous copy may still be closing, so give it a moment.
        _instance = new SingleInstance(updated ? TimeSpan.FromSeconds(10) : TimeSpan.Zero);
        if (!_instance.IsFirst)
        {
            if (!background) _instance.SignalFirst();
            Shutdown();
            return;
        }

#if !DEBUG
        if (Install.IsSingleFile && !Install.IsRunningInstalled && Install.TryInstall())
        {
            // Let go of the single-instance lock so the installed copy can take it.
            _instance.Dispose();
            _instance = null;
            if (Install.TryLaunchInstalled(e.Args))
            {
                Shutdown();
                return;
            }
            _instance = new SingleInstance(TimeSpan.Zero);
        }
#endif

        if (!WinFsp.EnsureInstalled())
        {
            Shutdown();
            return;
        }

        try
        {
            _engine = new DriveEngine();
        }
        catch (Exception ex)
        {
            Log.Error("Could not create the drive engine", ex);
            MessageDialog.ShowError("UniDrive couldn't start", ex.Message);
            Shutdown();
            return;
        }

        _viewModel = new MainViewModel(_engine, Dispatcher);
        _window = new MainWindow { DataContext = _viewModel };
        _viewModel.Owner = _window;

        _tray = new TrayIcon();
        _tray.OpenWindowRequested += ShowWindow;
        _tray.OpenDriveRequested += () => _viewModel.OpenDrive();
        _tray.AddAccountRequested += () =>
        {
            ShowWindow();
            _viewModel.SelectedPage = MainViewModel.AccountsPage;
            _viewModel.AddAccountCommand.Execute(null);
        };
        _tray.SettingsRequested += () =>
        {
            _viewModel.SelectedPage = MainViewModel.SettingsPage;
            ShowWindow();
        };
        _tray.CheckForUpdatesRequested += () => _ = CheckForUpdatesAsync();
        _viewModel.Settings.CheckForUpdatesRequested += () => _ = CheckForUpdatesAsync();
        _tray.QuitRequested += () => _ = QuitAsync();
        _viewModel.Refreshed += () => _tray?.Update(_viewModel.TraySummary, _viewModel.IsMounted);
        _viewModel.Notification += (title, message, isError) => _tray?.Notify(title, message, isError);
        _tray.Update(_viewModel.TraySummary, false);

        _instance.ListenForActivation(() => Dispatcher.BeginInvoke(ShowWindow));

        if (!background) ShowWindow();

        _ = _viewModel.StartAsync(_lifetime.Token);

        _ = Task.Run(Updater.DeleteLeftoversAsync);
        if (updated) _tray.Notify("UniDrive", "Updated to " + AppVersion.Current, false);
        ScheduleUpdateChecks();
    }

    /// <summary>Look quietly for a new version a minute after starting, then once a day.</summary>
    private void ScheduleUpdateChecks()
    {
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(24);
            try
            {
                var update = await Updater.CheckAsync(_lifetime.Token);
                if (update is not null && !_quitting)
                    _tray?.Notify("Update available", $"UniDrive {update.Version} is ready. Click to see what's new.",
                        false, () => OfferUpdate(update));
            }
            catch (Exception ex)
            {
                Log.Error("Automatic update check failed", ex);
            }
        };
        _updateTimer.Start();
    }

    /// <summary>A check the user asked for, so it always answers with a dialog.</summary>
    private async Task CheckForUpdatesAsync()
    {
        if (_checkingForUpdates || _updateDialogOpen || _quitting) return;
        _checkingForUpdates = true;
        try
        {
            var update = await Updater.CheckAsync(_lifetime.Token);
            if (_quitting) return;
            if (update is not null) OfferUpdate(update);
            else MessageDialog.ShowMessage(_window, $"You're up to date ({AppVersion.Current})",
                "There's no newer version of UniDrive.");
        }
        catch (Exception ex)
        {
            Log.Error("Update check failed", ex);
            if (!_quitting)
                MessageDialog.ShowMessage(_window, "Couldn't check for updates",
                    "Check your internet connection and try again.");
        }
        finally
        {
            _checkingForUpdates = false;
        }
    }

    private void OfferUpdate(UpdateInfo update)
    {
        if (_updateDialogOpen || _quitting) return;
        _updateDialogOpen = true;
        try
        {
            var heading = $"UniDrive {update.Version} is available";
            var notes = update.Notes.Length > 0 ? update.Notes : "You have version " + AppVersion.Current + ".";
            if (!Install.IsSingleFile)
            {
                // A developer build is many files, so there is no single exe to replace.
                if (MessageDialog.Confirm(_window, heading, notes, "Open download page", "Later"))
                    Process.Start(new ProcessStartInfo(Updater.ReleasesPage) { UseShellExecute = true })?.Dispose();
                return;
            }

            var installed = MessageDialog.ConfirmAndRun(_window, heading, notes, "Update now", "Later",
                "The update couldn't be installed. Check your internet connection and try again.",
                (progress, ct) => Updater.DownloadAndSwapAsync(update, progress, ct));
            if (installed) _ = QuitAsync(restart: true);
        }
        finally
        {
            _updateDialogOpen = false;
        }
    }

    private void ShowWindow()
    {
        if (_quitting || _window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
    }

    private async Task QuitAsync(bool restart = false)
    {
        if (_quitting) return;
        _quitting = true;
        _lifetime.Cancel();
        _updateTimer?.Stop();
        _viewModel?.Dispose();
        _window?.Hide();
        _tray?.Dispose();
        _tray = null;
        await StopEngineAsync();
        if (restart)
        {
            // The drive is unmounted now; let go of the single-instance lock before the new copy asks for it.
            _instance?.Dispose();
            _instance = null;
            try
            {
                Updater.StartUpdated();
            }
            catch (Exception ex)
            {
                Log.Error("Starting the updated app failed", ex);
                MessageDialog.ShowError("Update installed", "Please start UniDrive again.");
            }
        }
        Shutdown();
    }

    private async Task StopEngineAsync()
    {
        var engine = _engine;
        _engine = null;
        if (engine is null) return;
        try
        {
            await Task.Run(async () =>
            {
                await engine.StopAsync();
                await engine.DisposeAsync();
            }).WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception ex)
        {
            Log.Error("Error while stopping the drive", ex);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        // Windows is signing out or shutting down: unmount before the process is ended.
        var engine = _engine;
        _engine = null;
        if (engine is null) return;
        _quitting = true;
        try
        {
            Task.Run(() => engine.StopAsync()).Wait(TimeSpan.FromSeconds(4));
        }
        catch (Exception ex)
        {
            Log.Error("Error while stopping the drive at sign-out", ex);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled UI exception", e.Exception);
        e.Handled = true;
        _viewModel?.ReportError("Something went wrong. Details were saved to the log file.");
    }
}
