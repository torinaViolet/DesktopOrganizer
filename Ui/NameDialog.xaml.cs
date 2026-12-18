using System;
using System.Windows;
using System.Windows.Input;

namespace DesktopOrganizer.Ui;

public partial class NameDialog : Window
{
    private readonly Func<string, string?>? _validate;

    public string Value { get; private set; } = "";

    internal NameDialog(string title, string initial, int maxLength, Func<string, string?>? validate)
    {
        _validate = validate;
        InitializeComponent();
        Title = title;
        NameField.MaxLength = maxLength;
        NameField.Text = initial;
    }

    private void DialogLoaded(object sender, RoutedEventArgs e) =>
        WindowAnimations.AnimateOpen(RootCard, fromScale: 0.955, fromOffsetY: 9, durationMs: 165);

    private void FocusName(object? sender, EventArgs e)
    {
        NameField.Focus();
        NameField.SelectAll();
    }

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            e.Handled = true;
            DragMove();
        }
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        var candidate = NameField.Text.Trim();
        var error = candidate.Length == 0 ? "请输入名称" : _validate?.Invoke(candidate);
        if (error is not null)
        {
            ValidationText.Text = error;
            ValidationText.Visibility = Visibility.Visible;
            NameField.Focus();
            return;
        }

        Value = candidate;
        DialogResult = true;
    }
}
