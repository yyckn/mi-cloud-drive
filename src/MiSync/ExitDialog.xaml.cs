using System.Windows;

namespace MiSync;

public partial class ExitDialog : Window
{
    public ExitDialog(Window owner, bool signedIn)
    {
        InitializeComponent();
#if NETFRAMEWORK
        FrameworkTheme.TrackCaption(this);
#endif
        if (owner.IsVisible && owner.WindowState != WindowState.Minimized)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else ShowInTaskbar = true;

        if (!signedIn)
            Explanation.Text = "应用将停止运行，托盘图标也会消失。你可以随时重新打开应用。";
    }

    private void CancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
    private void ConfirmClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
