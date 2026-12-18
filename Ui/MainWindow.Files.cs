using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

public partial class MainWindow
{
    private sealed record FileFilter(string Name, int Count);
    private bool _syncingTypes;
    private string? _newFile;
    private bool InDesktopView => !Searching && !IsSelecting && _folder is null &&
        CategoryTabs.SelectedItem is Category { Scope: LauncherScope.Desktop or LauncherScope.Inbox };

    private void DesktopRightClick(object sender, MouseButtonEventArgs e)
    {
        if (!InDesktopView || !IsDesktopBackground(e.OriginalSource as DependencyObject)) return;
        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = AppArea, Placement = PlacementMode.MousePoint };
        _controller.FillDesktopMenu(menu);
        TrackMenu(menu);
        menu.IsOpen = true;
    }

    internal bool IsDesktopBackground(DependencyObject? hit)
    {
        for (var node = hit; node is not null; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is ButtonBase or TextBoxBase or LauncherTile or ScrollBar || node == HeaderCommands ||
                node == CategoryTabs || node == TypeFilter || node == SearchHost) return false;
            if (node == RootCard) return true;
        }
        return false;
    }

    private void NewOnDesktop(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        _controller.FillCreateMenu(menu);
        OpenMenu(menu, (Button)sender);
    }

    internal void FileCreated(string path)
    {
        ExitSelection();
        if (TypeFilter.SelectedIndex > 0) TypeFilter.SelectedIndex = 0;
        _newFile = path;
    }

    private void RevealNewFile()
    {
        if (_newFile is null) return;
        var index = Array.FindIndex(_flatCards, i => i is AppCard a &&
            string.Equals(a.App.LaunchPath, _newFile, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        _newFile = null;
        SetSelectedIndex(index);
    }

    internal void SelectFile(AppCard card)
    {
        var index = Array.FindIndex(_flatCards, i => i is AppCard a && a.App.Key == card.App.Key);
        if (index >= 0 && _selectedIndex != index) SetSelectedIndex(index);
    }

    private LauncherItem[] FilterDesktop(LauncherItem[] cards, LauncherScope scope)
    {
        if (scope is not (LauncherScope.Desktop or LauncherScope.Inbox)) return cards;
        var inbox = scope == LauncherScope.Inbox;
        UndoArchiveButton.Visibility = _controller.CanUndoArchive ? Visibility.Visible : Visibility.Collapsed;
        ArchiveButton.Visibility = inbox ? Visibility.Visible : Visibility.Collapsed;
        TypeFilter.Visibility = FilterButton.Visibility = Visibility.Collapsed;
        FileTips.Visibility = inbox ? Visibility.Collapsed : Visibility.Visible;
        if (!inbox) return cards;

        var files = cards.SelectMany(item => item is AppCard card ? new[] { card } : ((FolderCard)item).Apps).ToArray();
        var counts = files.CountBy(card => DesktopFiles.Category(card.App)).ToDictionary();
        FileFilter[] filters = [new("全部", files.Length),
            .. DesktopFiles.Categories.Select(type => new FileFilter(type, counts.GetValueOrDefault(type)))];
        if (!TypeFilter.Items.Cast<FileFilter>().SequenceEqual(filters))
        {
            _syncingTypes = true;
            var index = Math.Max(TypeFilter.SelectedIndex, 0);
            TypeFilter.ItemsSource = filters;
            TypeFilter.SelectedIndex = index;
            _syncingTypes = false;
        }
        if (ActiveType is { } type)
            cards = cards.Select(item => item is FolderCard folder ? FilterFolder(folder, false) : item)
                .Where(item => item is FolderCard { Apps.Length: > 0 } ||
                    item is AppCard card && DesktopFiles.Category(card.App) == type).ToArray();
        ArchiveButton.IsEnabled = cards.Length > 0;
        UpdateTypePicker();
        return cards;
    }

    private void FileBarResized(object sender, SizeChangedEventArgs e) => UpdateTypePicker();

    private void UpdateTypePicker()
    {
        if (CategoryTabs.SelectedItem is not Category { Scope: LauncherScope.Inbox }
            || TypeFilter.SelectedItem is not FileFilter current) return;
        var compact = FileBar.ActualWidth < (_controller.CanUndoArchive ? 875 : 790);
        TypeFilter.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        FilterButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        FilterButton.Content = $"{current.Name}  {current.Count}  ▾";
    }

    private void ChooseFilter(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var filter in TypeFilter.Items.Cast<FileFilter>())
        {
            var option = new MenuItem { Header = $"{filter.Name}    {filter.Count}", IsCheckable = true,
                IsChecked = Equals(filter, TypeFilter.SelectedItem) };
            option.Click += (_, _) => TypeFilter.SelectedItem = filter;
            menu.Items.Add(option);
        }
        OpenMenu(menu, FilterButton);
    }

    private string? ActiveType => CategoryTabs.SelectedItem is Category { Scope: LauncherScope.Inbox } && !Searching
        && TypeFilter.SelectedIndex > 0 ? ((FileFilter)TypeFilter.SelectedItem).Name : null;

    private FolderCard FilterFolder(FolderCard folder, bool showAll) =>
        !showAll && ActiveType is { } type
            ? folder with { Apps = folder.Apps.Where(card => DesktopFiles.Category(card.App) == type).ToArray() } : folder;

    private void TypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTypes || TypeFilter.SelectedIndex < 0) return;
        ExitSelection();
        CloseOpenFolder();
        RenderCards(resetScroll: true);
    }

    private void ArchiveSelected(object sender, RoutedEventArgs e)
    {
        EnterSelection();
        if (_selectedIndex >= 0 && _selectedIndex < _flatCards.Length)
            ToggleSelection(_flatCards[_selectedIndex]);
    }

    private void ArchiveBatch(object sender, RoutedEventArgs e)
    {
        if (_controller.Archive(_selection.ToArray())) ExitSelection();
    }

    private void UndoArchive(object sender, RoutedEventArgs e) => _controller.UndoArchive();
}
