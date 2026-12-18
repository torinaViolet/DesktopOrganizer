using System.Windows;
using System.Windows.Input;

namespace DesktopOrganizer.Ui;

public partial class ConfirmActionDialog : Window
{
    internal ConfirmActionDialog(Window? owner, string title, string summary, string[] details, string note, string action)
    {
        InitializeComponent();
        Owner = owner;
        if (owner is null) WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = title;
        Summary.Text = summary;
        Details.ItemsSource = details;
        Note.Text = note;
        ConfirmButton.Content = action;
        Loaded += (_, _) =>
        {
            WindowAnimations.AnimateOpen(RootCard, 0.97, 8, 155);
            CancelButton.Focus();
        };
    }

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Confirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
