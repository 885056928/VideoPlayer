using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VideoPlayer.Enums;
using VideoPlayer.Tests.Fakes;
using VideoPlayer.Views;
using Xunit;

namespace VideoPlayer.Tests.Unit.Views;

public sealed class PlayerViewPlaybackClickTests
{
    [WpfTheory]
    [InlineData(PlaybackState.Playing, false, 0, 1)]
    [InlineData(PlaybackState.Paused, true, 1, 0)]
    [InlineData(PlaybackState.None, false, 0, 0)]
    [InlineData(PlaybackState.Opening, false, 0, 0)]
    public async Task VideoSurface_LeftClick_TogglesOnlyPlayingOrPausedMedia(
        PlaybackState state,
        bool fullscreen,
        int expectedPlayCalls,
        int expectedPauseCalls)
    {
        var fixture = new PlayerViewModelFixture(1);
        await using var viewModel = fixture.ViewModel;
        viewModel.PlaybackState = state;
        using var view = new PlayerView { DataContext = viewModel };
        view.SetFullscreenMode(fullscreen);
        var surface = Assert.IsType<Grid>(view.FindName("OverlayRoot"));

        surface.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonDownEvent
        });
        if (viewModel.TogglePlaybackCommand.ExecutionTask is { } execution)
        {
            await execution;
        }

        Assert.Equal(expectedPlayCalls, fixture.Player.PlayCallCount);
        Assert.Equal(expectedPauseCalls, fixture.Player.PauseCallCount);
    }
}
