using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

public partial class FilePreviewWindow : Window
{
    private readonly CatalogApp _item;
    private readonly CancellationTokenSource _closing = new();
    private int _page;
    private bool _loading;

    internal FilePreviewWindow(CatalogApp item)
    {
        InitializeComponent();
        _item = item;
        Title = FileName.Text = Path.GetFileName(item.LaunchPath);
        FileName.ToolTip = item.LaunchPath;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24);
        Closed += (_, _) => { _closing.Cancel(); _closing.Dispose(); };
    }

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void WindowLoaded(object sender, RoutedEventArgs e)
    {
        WindowAnimations.AnimateOpen(RootCard, 0.97, 8, 155);
        DisplayPage(0);
    }

    private async void DisplayPage(int page)
    {
        if (_loading) return;
        _loading = true;
        Paging.IsEnabled = false;
        var cancel = _closing.Token;
        try
        {
            var result = await FilePreview.ReadAsync(_item, page, cancel);
            if (cancel.IsCancellationRequested) return;
            _page = page;
            Message.Visibility = Visibility.Collapsed;
            Details.Text = result.Summary;
            Picture.Source = result.Image;
            Excerpt.Visibility = result.Text is null ? Visibility.Collapsed : Visibility.Visible;
            Excerpt.Text = result.Text ?? "";
            Paging.Visibility = result.Pages > 1 ? Visibility.Visible : Visibility.Collapsed;
            PageCounter.Text = $"{page + 1} / {result.Pages}";
            Previous.IsEnabled = page > 0;
            Next.IsEnabled = page + 1 < result.Pages;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (cancel.IsCancellationRequested) return;
            Details.Text = "预览不可用";
            Message.Visibility = Visibility.Visible;
            Picture.Source = null;
            Message.Text = "无法读取预览，可尝试用默认程序打开。";
            Message.ToolTip = ex.Message;
        }
        finally { _loading = false; Paging.IsEnabled = true; }
    }

    private void PreviewKeys(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Escape)
        {
            e.Handled = true;
            if (!e.IsRepeat) Close();
        }
        else if (Paging.Visibility == Visibility.Visible && e.Key is Key.Left or Key.Right)
        {
            e.Handled = true;
            if (e.Key == Key.Left && Previous.IsEnabled) DisplayPage(_page - 1);
            if (e.Key == Key.Right && Next.IsEnabled) DisplayPage(_page + 1);
        }
    }

    private void PreviousPage(object sender, RoutedEventArgs e) => DisplayPage(_page - 1);
    private void NextPage(object sender, RoutedEventArgs e) => DisplayPage(_page + 1);
    private void OpenOriginal(object sender, RoutedEventArgs e) => DialogResult = true;
}
