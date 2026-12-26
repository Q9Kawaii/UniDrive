using System.ComponentModel;
using System.Windows;
using UniDrive.App.Infrastructure;

namespace UniDrive.App.Views;

/// <summary>A long job run inside a dialog. Report a fraction from 0 to 1, or a negative number if unknown.</summary>
public delegate Task DialogWork(IProgress<double> progress, CancellationToken ct);

public partial class MessageDialog : Window
{
    private readonly CancellationTokenSource _cancel = new();
    private DialogWork? _work;
    private bool _working;

    private MessageDialog(Window? owner, string heading, string body, string confirm, string cancel = "Cancel")
    {
        InitializeComponent();
        NativeMethods.UseDarkTitleBar(this);
        Heading.Text = heading;
        Body.Text = body;
        ConfirmButton.Content = confirm;
        CancelButton.Content = cancel;
        if (owner is { IsVisible: true })
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
        }
    }

    public static bool Confirm(Window? owner, string heading, string body, string confirm, string cancel = "Cancel") =>
        new MessageDialog(owner, heading, body, confirm, cancel).ShowDialog() == true;

    public static void ShowError(string heading, string body) => ShowMessage(null, heading, body);

    public static void ShowMessage(Window? owner, string heading, string body)
    {
        var dialog = new MessageDialog(owner, heading, body, "OK");
        dialog.CancelButton.Visibility = Visibility.Collapsed;
        dialog.ConfirmButton.IsDefault = true;
        dialog.ShowDialog();
    }

    /// <summary>
    /// Asks first, then runs the job with a progress bar. True only if the job finished;
    /// if it fails the dialog stays open and shows <paramref name="failure"/>.
    /// </summary>
    public static bool ConfirmAndRun(Window? owner, string heading, string body, string confirm, string cancel,
        string failure, DialogWork work)
    {
        var dialog = new MessageDialog(owner, heading, body, confirm, cancel) { _work = work };
        dialog._failure = failure;
        return dialog.ShowDialog() == true;
    }

    private string _failure = "";

    private async void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (_work is null)
        {
            DialogResult = true;
            return;
        }

        _working = true;
        ConfirmButton.Visibility = Visibility.Collapsed;
        CancelButton.Content = "Cancel";
        Progress.Visibility = Visibility.Visible;
        var progress = new Progress<double>(fraction =>
        {
            Progress.IsIndeterminate = fraction < 0;
            Progress.Value = fraction < 0 ? 1 : fraction;
        });
        try
        {
            await _work(progress, _cancel.Token);
            _working = false;
            DialogResult = true;
        }
        catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
        {
            _working = false;
            Close();
        }
        catch (Exception ex)
        {
            _working = false;
            Log.Error(Heading.Text, ex);
            if (!IsLoaded) return;
            Body.Text = _failure;
            Progress.Visibility = Visibility.Collapsed;
            CancelButton.Content = "Close";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_working) return;
        // Stop the job first; the dialog closes once it has wound down.
        e.Cancel = true;
        _cancel.Cancel();
    }
}
