using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using VideoPlayer.Enums;
using VideoPlayer.Tests.Fakes;
using VideoPlayer.Views;
using Xunit;

namespace VideoPlayer.Tests.Unit.Views;

public sealed class PlayerViewPlaybackClickTests
{
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [WpfFact]
    public async Task VideoOverlay_NativeClickOnPlaylistArrow_DoesNotTogglePlayback()
    {
        var fixture = new PlayerViewModelFixture(1);
        await using var viewModel = fixture.ViewModel;
        viewModel.PlaybackState = PlaybackState.Playing;
        using var view = new PlayerView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 420, Height = 320, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var surface = Assert.IsType<Grid>(view.FindName("OverlayRoot"));
            var edge = Assert.IsType<Button>(view.FindName("PlaylistEdgeButton"));
            var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(surface));
            var root = Assert.IsAssignableFrom<UIElement>(source.RootVisual);
            var target = Assert.IsAssignableFrom<CompositionTarget>(source.CompositionTarget);
            Assert.True(edge.ActualWidth > 0);
            var point = target.TransformToDevice.Transform(
                edge.TranslatePoint(new Point(edge.ActualWidth / 2, edge.ActualHeight / 2), root));

            var coordinates = (int)point.X | ((int)point.Y << 16);
            SendMessageW(source.Handle, 0x0201, 1, coordinates);
            SendMessageW(source.Handle, 0x0202, 0, coordinates);

            Assert.Null(viewModel.TogglePlaybackCommand.ExecutionTask);
            Assert.Equal(0, fixture.Player.PauseCallCount);
        }
        finally
        {
            window.Close();
        }
    }

    [WpfTheory]
    [InlineData(PlaybackState.Playing, false, false, 0, 1)]
    [InlineData(PlaybackState.Paused, true, false, 1, 0)]
    [InlineData(PlaybackState.Playing, false, true, 0, 1)]
    public async Task VideoOverlay_NativeLeftButtonMessage_TogglesPlaybackWithoutWpfMouseFocus(
        PlaybackState state,
        bool fullscreen,
        bool doubleClick,
        int expectedPlayCalls,
        int expectedPauseCalls)
    {
        var fixture = new PlayerViewModelFixture(1);
        await using var viewModel = fixture.ViewModel;
        viewModel.PlaybackState = state;
        using var view = new PlayerView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 420, Height = 320, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            view.SetFullscreenMode(fullscreen);
            var surface = Assert.IsType<Grid>(view.FindName("OverlayRoot"));
            var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(surface));
            Assert.NotSame(window, Window.GetWindow(surface));

            // 发给本测试创建的 VLC 浮窗，不移动全局鼠标，也不依赖桌面焦点。
            SendMessageW(source.Handle, 0x0201, 1, 40 | (40 << 16));
            if (doubleClick)
            {
                // WPF 窗口默认可能收到两条普通按下消息，双击仍只执行一次。
                SendMessageW(source.Handle, 0x0202, 0, 40 | (40 << 16));
                SendMessageW(source.Handle, 0x0201, 1, 40 | (40 << 16));
            }

            if (viewModel.TogglePlaybackCommand.ExecutionTask is { } execution)
            {
                await execution;
            }

            Assert.Equal(expectedPlayCalls, fixture.Player.PlayCallCount);
            Assert.Equal(expectedPauseCalls, fixture.Player.PauseCallCount);
        }
        finally
        {
            window.Close();
        }
    }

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
