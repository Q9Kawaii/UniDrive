using System.Windows;
using UniDrive.App.Infrastructure;

namespace UniDrive.App.Views;

public partial class MessageDialog : Window
{
    private MessageDialog(Window? owner, string heading, string body, string confirm)
    {
        InitializeComponent();
        NativeMethods.UseDarkTitleBar(this);
        Heading.Text = heading;
        Body.Text = body;
        ConfirmButton.Content = confirm;
        if (owner is { IsVisible: true })
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    public static bool Confirm(Window? owner, string heading, string body, string confirm) =>
        new MessageDialog(owner, heading, body, confirm).ShowDialog() == true;

    public static void ShowError(string heading, string body)
    {
        var dialog = new MessageDialog(null, heading, body, "OK");
        dialog.CancelButton.Visibility = Visibility.Collapsed;
        dialog.ConfirmButton.IsDefault = true;
        dialog.ShowDialog();
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
