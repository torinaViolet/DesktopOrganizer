using System.Windows;
using System.Windows.Input;

namespace DesktopOrganizer.Ui;

public partial class ScriptFailureDialog : Window
{
    internal ScriptFailureDialog(string app, string details)
    {
        InitializeComponent();
        if (Application.Current?.MainWindow?.IsVisible != true)
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        AppName.Text = app;
        Output.Text = details;
    }

    private void DialogLoaded(object sender, RoutedEventArgs e) =>
        WindowAnimations.AnimateOpen(RootCard, fromScale: 0.955, fromOffsetY: 9, durationMs: 165);

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            e.Handled = true;
            DragMove();
        }
    }

    private void LaunchAnyway(object sender, RoutedEventArgs e) => DialogResult = true;
}
