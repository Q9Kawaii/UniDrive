using System.ComponentModel;
using System.Windows;
using UniDrive.App.Infrastructure;

namespace UniDrive.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        NativeMethods.UseDarkTitleBar(this);
        Icon = AppIcon.CreateImageSource();
    }

    /// <summary>Closing only hides the window; the drive stays available until Quit.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        e.Cancel = true;
        Hide();
    }
}
