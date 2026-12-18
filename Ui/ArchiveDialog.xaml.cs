using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using DesktopOrganizer.Core;
using Microsoft.Win32;

namespace DesktopOrganizer.Ui;

public partial class ArchiveDialog : Window
{
    private readonly string _desktop;
    private readonly CatalogApp[] _items;
    private bool _moving;
    private bool _undo;
    internal Func<ArchiveMove[], Task> Commit { private get; set; } = null!;
    internal ArchiveMove[] Moves { get; private set; } = [];

    internal ArchiveDialog(string desktop, CatalogApp[] items, string directory)
    {
        _desktop = desktop;
        _items = items;
        InitializeComponent();
        Location.Text = directory;
        MoveList.MaxHeight = Math.Clamp(SystemParameters.WorkArea.Height - 350, 72, 215);
        if (items.Length > 0) RefreshPlan();
        Closing += (_, args) => args.Cancel = _moving;
        Loaded += (_, _) => WindowAnimations.AnimateOpen(RootCard, 0.97, 6, 155);
    }

    internal static ArchiveDialog ForUndo(string desktop, ArchiveMove[] moves)
    {
        var dialog = new ArchiveDialog(desktop, [], desktop) { _undo = true, Moves = moves };
        dialog.Title = dialog.Heading.Text = "撤销归档";
        dialog.ChangeFolder.Visibility = dialog.Categorize.Visibility = Visibility.Collapsed;
        dialog.Summary.Margin = new Thickness(0, 16, 0, 9);
        dialog.Summary.Text = $"移回桌面  ·  {moves.Length} 项";
        dialog.Plans.ItemsSource = moves.Select(m => new { Name = m.ResultName, Destination = m.Source });
        dialog.Note.Text = "文件将移回原来的桌面位置。若有同名项目，本次撤销会停止，不会覆盖已有文件。";
        dialog.Confirm.Content = "移回桌面";
        return dialog;
    }

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Choose(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择收纳目录", Multiselect = false };
        if (Directory.Exists(Location.Text)) picker.InitialDirectory = Location.Text;
        if (picker.ShowDialog(this) != true) return;
        Location.Text = picker.FolderName;
        RefreshPlan();
    }

    private void Rebuild(object sender, RoutedEventArgs e) => RefreshPlan();

    private void RefreshPlan()
    {
        Location.ToolTip = Location.Text;
        try
        {
            Moves = DesktopArchive.Plan(_desktop, _items, Location.Text, Categorize.IsChecked == true);
            var renamed = Moves.Count(m => m.Renamed);
            Summary.Text = $"移动预览  ·  {Moves.Length} 项" + (renamed > 0 ? $"　其中 {renamed} 项重名，已自动加序号" : "");
            Note.Text = "确认后，原件将从桌面移到上方位置，并加入收藏。本次运行期间可撤销归档。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Moves = [];
            Summary.Text = "暂时无法归档";
            Note.Text = ex.Message;
        }
        Plans.ItemsSource = Moves;
        Confirm.IsEnabled = Moves.Length > 0;
    }

    private async void Accept(object sender, RoutedEventArgs e)
    {
        if (_moving || Moves.Length == 0) return;
        _moving = true;
        RootCard.IsEnabled = false;
        Note.Text = _undo ? "正在移回桌面…" : "正在归档，请稍候…";
        try
        {
            await Commit(Moves);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Note.Text = ex.Message;
            return;
        }
        finally
        {
            _moving = false;
            RootCard.IsEnabled = true;
        }
        DialogResult = true;
    }
}
