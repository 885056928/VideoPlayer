using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using VideoPlayer.Views;
using Xunit;

namespace VideoPlayer.Tests.Unit.Views;

public sealed class PlaylistViewLayoutTests
{
    [StaFact]
    public void Layout_HasCountHeaderThumbnailAndIconActions()
    {
        var view = new PlaylistView();

        Assert.IsType<TextBlock>(view.FindName("PlaylistCountText"));
        var list = Assert.IsType<ListBox>(view.FindName("PlaylistListBox"));
        Assert.NotNull(list.ItemTemplate);
        Assert.Equal(SelectionMode.Extended, list.SelectionMode);
        Assert.IsType<ToggleButton>(view.FindName("PinPlaylistButton"));
        Assert.IsType<Button>(view.FindName("RecyclePlaylistFilesButton"));
        Assert.IsType<Button>(view.FindName("DeletePlaylistItemButton"));
        Assert.IsType<Button>(view.FindName("ClearPlaylistButton"));
    }
}
