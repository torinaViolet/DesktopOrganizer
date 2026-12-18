using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

public partial class UninstallDialog : Window
{
    internal UninstallDialog(AppCard card, UninstallOption option, ImageSource? icon)
    {
        InitializeComponent();
        Product.Text = option.Name;
        Product.ToolTip = option.Name;
        var details = new[] { option.Publisher, option.Version, card.Name == option.Name ? null : $"启动台名称  {card.Name}" };
        Details.Text = string.Join("  ·  ", details.Where(t => !string.IsNullOrWhiteSpace(t)));
        Details.ToolTip = Details.Text;
        if (Details.Text.Length == 0) Details.Visibility = Visibility.Collapsed;
        Method.Text = option.PackageId != null ? "Windows 应用包" :
            option.Command?.Installer == true ? "Windows Installer" : "应用自带的卸载程序";
        Destination.Text = option.PackageId ?? option.Command?.FileName;
        if (option.Command is { Arguments.Length: > 0 } command)
            Destination.Text += "\n" + command.Arguments;
        if (icon == null) Fallback.Text = card.FallbackGlyph;
        else AppIcon.Source = icon;
    }

    private void LoadedDialog(object sender, RoutedEventArgs e)
    {
        CancelButton.Focus();
        WindowAnimations.AnimateOpen(RootCard);
    }

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Confirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
