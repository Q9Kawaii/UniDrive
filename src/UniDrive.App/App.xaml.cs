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

        _instance = new SingleInstance();
        if (!_instance.IsFirst)
        {
            if (!background) _instance.SignalFirst();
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
        _tray.QuitRequested += () => _ = QuitAsync();
        _viewModel.Refreshed += () => _tray?.Update(_viewModel.TraySummary, _viewModel.IsMounted);
        _viewModel.Notification += (title, message, isError) => _tray?.Notify(title, message, isError);
        _tray.Update(_viewModel.TraySummary, false);

        _instance.ListenForActivation(() => Dispatcher.BeginInvoke(ShowWindow));

        if (!background) ShowWindow();

        _ = _viewModel.StartAsync(_lifetime.Token);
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

    private async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        _lifetime.Cancel();
        _viewModel?.Dispose();
        _window?.Hide();
        _tray?.Dispose();
        _tray = null;
        await StopEngineAsync();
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
