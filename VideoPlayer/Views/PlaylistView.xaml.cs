using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

using Serilog;
using VideoPlayer.Models;
using VideoPlayer.ViewModels;

namespace VideoPlayer.Views;

public partial class PlaylistView : UserControl
{
    public PlaylistView()
    {
        InitializeComponent();
    }

    internal Func<IReadOnlyList<PlaylistItem>, Task>? RecycleFilesAsync { get; init; }

    internal bool IsEditing { get; private set; }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            DataContext is PlaylistViewModel viewModel)
        {
            await viewModel.AddPathsAsync(paths, recursive: true);
        }
    }

    private void OnPlaylistDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left
            && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(PlaylistListBox, source) is ListBoxItem { DataContext: PlaylistItem item }
            && DataContext is PlaylistViewModel viewModel)
        {
            viewModel.RequestPlay(item);
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var hasSelection = PlaylistListBox.SelectedItems.Count > 0;
        DeletePlaylistItemButton.IsEnabled = hasSelection;
        RecyclePlaylistFilesButton.IsEnabled = hasSelection;
    }

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete)
        {
            return;
        }

        e.Handled = true;
        await EditSelectionAsync(recycleFiles: false);
    }

    private async void OnRemoveSelected(object sender, RoutedEventArgs e)
        => await EditSelectionAsync(recycleFiles: false);

    private async void OnRecycleSelected(object sender, RoutedEventArgs e)
        => await EditSelectionAsync(recycleFiles: true);

    private async Task EditSelectionAsync(bool recycleFiles)
    {
        if (IsEditing || DataContext is not PlaylistViewModel viewModel)
        {
            return;
        }

        // 移除项目时 WPF 会改变选择集合，先记录本次操作的目标。
        var items = PlaylistListBox.SelectedItems.Cast<PlaylistItem>().ToArray();
        var recycle = RecycleFilesAsync;
        if (items.Length == 0 || (recycleFiles && recycle is null))
        {
            return;
        }

        var host = Window.GetWindow(this);
        var owner = host?.Owner ?? host;
        IsEditing = true;
        try
        {
            if (recycleFiles)
            {
                var names = string.Join("\n", items.Take(5).Select(item => item.FileName));
                if (items.Length > 5)
                {
                    names += "\n…";
                }

                var answer = MessageBox.Show(owner,
                    $"将选中的 {items.Length} 个本地视频移入回收站，并从播放列表移除？\n\n{names}",
                    "删除本地文件", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            IsEnabled = false;
            if (recycleFiles)
            {
                await recycle!(items);
            }
            else
            {
                await viewModel.RemoveItemsAsync(items);
            }
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Failed to edit selected playlist items.");
            viewModel.LastError = "无法完成选中项目的操作。";
        }
        finally
        {
            IsEnabled = true;
            IsEditing = false;
        }

        if (!string.IsNullOrEmpty(viewModel.LastError))
        {
            MessageBox.Show(owner, viewModel.LastError, "播放列表", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
