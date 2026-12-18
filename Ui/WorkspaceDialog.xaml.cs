using System;
using System.Windows;
using System.Windows.Input;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

public partial class WorkspaceDialog : Window
{
    private readonly Func<string, string, string?> _save;

    internal WorkspaceDialog(Workspace space, Func<string, string, string?> save)
    {
        _save = save;
        InitializeComponent();
        Title = space.Name.Length == 0 ? "新建工作空间" : "编辑工作空间";
        SpaceName.Text = space.Name;
        Gesture.Text = space.Hotkey;
        ContentRendered += (_, _) => { SpaceName.Focus(); SpaceName.SelectAll(); };
    }

    private void Clear(object sender, RoutedEventArgs e) => Gesture.Clear();

    private void Record(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape || (key is Key.Tab or Key.Return && Keyboard.Modifiers == ModifierKeys.None)) return;
        e.Handled = true;
        if (key is Key.Back or Key.Delete) Gesture.Clear();
        else if (!GlobalHotkey.IsModifierKey(key) && Keyboard.Modifiers != ModifierKeys.None)
            Gesture.Text = GlobalHotkey.Format(Keyboard.Modifiers, key);
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        var name = SpaceName.Text.Trim();
        var error = name.Length == 0 ? "请输入名称" : _save(name, Gesture.Text);
        if (error is null) DialogResult = true;
        else Error.Text = error;
    }
}
