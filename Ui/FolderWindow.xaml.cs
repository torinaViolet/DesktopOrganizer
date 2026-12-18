using System;
using System.Windows;
using System.Windows.Input;

namespace DesktopOrganizer.Ui;

public partial class FolderWindow : Window
{
    private readonly MainWindow _host;
    private FolderCard _folder;

    internal Guid FolderId => _folder.Id;
    internal FolderCard Folder => _folder;
    internal bool ShowAllMembers { get; private set; }

    internal FolderWindow(MainWindow owner, FolderCard folder)
    {
        _host = owner;
        _folder = folder;
        InitializeComponent();
        Owner = owner;
        Width = Math.Min(Width, Math.Max(1, SystemParameters.WorkArea.Width - 24));
        UpdateFolder(folder);
    }

    internal void UpdateFolder(FolderCard folder)
    {
        _folder = folder;
        Title = FolderTitle.Text = folder.Name;
        Members.ItemsSource = folder.Apps;

        var isFiltered = !ShowAllMembers && folder.TotalCount > folder.Apps.Length;
        FilterBanner.Visibility = isFiltered ? Visibility.Visible : Visibility.Collapsed;
        if (isFiltered)
            FilterSummary.Text = $"当前筛选显示 {folder.Apps.Length} / {folder.TotalCount} 个项目";

        var rows = Math.Max(1, (folder.Apps.Length + 3) / 4);
        var headerExtra = isFiltered ? 118 : 84;
        var tileHeight = TryFindResource("TileHeight") is double height ? height : 132;
        Height = Math.Min(Math.Min(620, headerExtra + (tileHeight + 6) * rows), Math.Max(1, SystemParameters.WorkArea.Height - 24));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        GlassBackdrop.Apply(this);
    }

    private void FolderLoaded(object sender, RoutedEventArgs e) =>
        WindowAnimations.AnimateOpen(RootCard, fromScale: 0.91, fromOffsetY: 10, durationMs: 200);

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            e.Handled = true;
            DragMove();
        }
    }

    private void ExpandAll(object sender, RoutedEventArgs e)
    {
        ShowAllMembers = true;
        _host.RefreshOpenFolder();
    }

    private void Rename(object sender, RoutedEventArgs e) => _host.Controller.RenameFolder(FolderId);
    private void CloseFolder(object sender, RoutedEventArgs e) => Close();

    private void FolderKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None
            && Keyboard.FocusedElement is FrameworkElement { DataContext: AppCard { App.IsFileItem: true } file })
        {
            e.Handled = true;
            if (!e.IsRepeat) _host.Controller.PreviewFile(file);
        }
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void FolderOver(object sender, DragEventArgs e)
    {
        e.Effects = _host.ReadDrag(e.Data) is { } source && !DockController.IsFolderKey(source)
            && new Rect(FolderArea.RenderSize).Contains(e.GetPosition(FolderArea))
            && _host.Controller.CanGroup(source, _folder) ? DragDropEffects.Move & e.AllowedEffects : DragDropEffects.None;
        e.Handled = true;
    }

    private void FolderDrop(object sender, DragEventArgs e)
    {
        FolderOver(sender, e);
        if (e.Effects == DragDropEffects.Move && _host.ReadDrag(e.Data) is { } source
            && !DockController.IsFolderKey(source)
            && !_host.Controller.GroupApp(source, _folder))
            e.Effects = DragDropEffects.None;
    }
}
