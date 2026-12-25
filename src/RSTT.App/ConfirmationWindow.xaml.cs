using System.Windows;
using RSTT.App.Infrastructure;

namespace RSTT.App;

/// <summary>Asks before RSTT does something the user may not expect or cannot undo.</summary>
public partial class ConfirmationWindow : Window
{
    internal ConfirmationWindow(string heading, string message, string confirmText, bool isDestructive)
    {
        InitializeComponent();
        Heading.Text = heading;
        Message.Text = message;
        ConfirmButton.Content = confirmText;
        if (isDestructive)
        {
            ConfirmButton.Style = (Style)FindResource("DangerButton");
        }

        ConfirmButton.IsDefault = !isDestructive;
        SourceInitialized += (_, _) => WindowFrame.Apply(this);
    }

    public static bool Ask(string heading, string message, string confirmText, bool isDestructive = false)
    {
        var window = new ConfirmationWindow(heading, message, confirmText, isDestructive);
        if (System.Windows.Application.Current.MainWindow is { IsVisible: true } owner)
        {
            window.Owner = owner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return window.ShowDialog() == true;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
