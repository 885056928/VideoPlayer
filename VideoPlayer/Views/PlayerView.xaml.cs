using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using VideoPlayer.Enums;
using VideoPlayer.Helpers;
using VideoPlayer.ViewModels;

namespace VideoPlayer.Views;

public partial class PlayerView : UserControl, IDisposable
{
    private static readonly TimeSpan ControlBarIdleTimeout = TimeSpan.FromSeconds(2);
    private readonly DispatcherTimer _controlBarTimer;
    private bool _isFullscreen;

    public PlayerView()
    {
        InitializeComponent();
        // Slider 的原生点击定位会标记事件已处理，仍需开启定位提交流程。
        SeekSlider.AddHandler(
            PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(SeekSlider_PreviewMouseLeftButtonDown),
            handledEventsToo: true);
        DataContextChanged += (_, args) => SeekPreviewPopup.DataContext = args.NewValue;
        SeekPreviewPopup.DataContext = DataContext;
        _controlBarTimer = new DispatcherTimer
        {
            Interval = ControlBarIdleTimeout
        };
        _controlBarTimer.Tick += ControlBarTimer_Tick;
        PreviewMouseMove += PlayerView_PreviewMouseMove;
        PreviewMouseDown += PlayerView_PreviewMouseDown;
        // 浮层鼠标事件不会路由到 PlayerView，复用同一唤醒逻辑保持全屏控制栏可用。
        OverlayRoot.PreviewMouseMove += PlayerView_PreviewMouseMove;
        OverlayRoot.PreviewMouseDown += PlayerView_PreviewMouseDown;
        Loaded += PlayerView_Loaded;
        Unloaded += PlayerView_Unloaded;
    }

    private void PlayerView_Loaded(object sender, RoutedEventArgs e)
    {
        ShowControlBar();
    }

    private void PlayerView_Unloaded(object sender, RoutedEventArgs e)
    {
        _controlBarTimer.Stop();
    }

    private void PlayerView_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        ShowControlBar();
    }

    private void PlayerView_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        ShowControlBar();
    }

    private async void OverlayRoot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 画面只切换正在播放或已暂停的媒体，双击的第二次按下不再切换。
        if (e.ClickCount != 1
            || DataContext is not PlayerViewModel viewModel
            || viewModel.PlaybackState is not (PlaybackState.Playing or PlaybackState.Paused)
            || !viewModel.TogglePlaybackCommand.CanExecute(null))
        {
            return;
        }

        e.Handled = true;
        try
        {
            await viewModel.TogglePlaybackCommand.ExecuteAsync(null);
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "Failed to toggle playback from a video surface click.");
        }
    }

    private void ControlBarTimer_Tick(object? sender, EventArgs e)
    {
        _controlBarTimer.Stop();
        if (ControlBarVisibilityPolicy.ShouldCollapseOnIdle(_isFullscreen))
        {
            ControlBar.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowControlBar()
    {
        ControlBar.Visibility = Visibility.Visible;
        _controlBarTimer.Stop();
        if (ControlBarVisibilityPolicy.ShouldStartAutoHideTimer(IsLoaded, _isFullscreen))
        {
            _controlBarTimer.Start();
        }
    }

    public void SetFullscreenMode(bool isFullscreen)
    {
        _isFullscreen = isFullscreen;
        _controlBarTimer.Stop();

        if (isFullscreen)
        {
            ShowControlBar();
            return;
        }

        ControlBar.Visibility = Visibility.Visible;
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "视频文件|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.ts;*.m2ts;*.webm|所有文件|*.*"
        };

        if (dialog.ShowDialog() == true && DataContext is PlayerViewModel viewModel)
        {
            await viewModel.OpenAsync(dialog.FileName);
        }
    }

    private async void Subtitle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not PlayerViewModel viewModel)
            {
                return;
            }

            if (viewModel.HasActiveSubtitle)
            {
                await viewModel.CloseSubtitleAsync();
                return;
            }

            var dialog = new OpenFileDialog
            {
                Filter = "字幕文件|*.srt;*.ass;*.ssa|所有文件|*.*"
            };
            if (dialog.ShowDialog() == true)
            {
                await viewModel.AddSubtitleAsync(dialog.FileName);
            }
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "Subtitle action failed.");
        }
    }

    private async void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not PlayerViewModel viewModel
            || viewModel.Duration <= TimeSpan.Zero
            || SeekSlider.ActualWidth <= 0)
        {
            return;
        }

        try
        {
            // 复用滑块按实际轨道和圆点尺寸计算的值，避免按总宽度重算造成定位偏移。
            viewModel.BeginSeek(TimeSpan.FromSeconds(SeekSlider.Value));
            if (e.Handled)
            {
                // 原生轨道点击已有目标值，立即提交，移出后松开也不依赖收到 MouseUp。
                await CommitSeekAsync();
            }
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "Failed to seek playback from a track click.");
        }
    }

    private async void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        await CommitSeekAsync();
    }

    private async void SeekSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        await CommitSeekAsync();
    }

    private void SeekSlider_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (IsSeekKey(e.Key) && DataContext is PlayerViewModel viewModel)
        {
            viewModel.BeginSeek();
        }
    }

    private async void SeekSlider_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (IsSeekKey(e.Key))
        {
            await CommitSeekAsync();
        }
    }

    private void SeekSlider_MouseMove(object sender, MouseEventArgs e)
    {
        if (DataContext is not PlayerViewModel viewModel
            || viewModel.Duration <= TimeSpan.Zero
            || SeekSlider.ActualWidth <= 0)
        {
            return;
        }

        var pointerX = e.GetPosition(SeekSlider).X;
        var position = SeekHoverMath.PositionFromRatio(
            pointerX,
            SeekSlider.ActualWidth,
            viewModel.Duration);
        // 实际定位由 Slider.Value 双向绑定处理；悬停坐标只用于预览，不能覆盖定位值。
        SeekPreviewPopup.HorizontalOffset = Math.Clamp(
            pointerX - 90,
            0,
            Math.Max(0, SeekSlider.ActualWidth - 180));
        if (!SeekPreviewPopup.IsOpen)
        {
            SeekPreviewPopup.IsOpen = true;
        }

        _ = viewModel.RequestFramePreviewAsync(position);
    }

    private void SeekSlider_MouseLeave(object sender, MouseEventArgs e)
    {
        SeekPreviewPopup.IsOpen = false;
        if (DataContext is PlayerViewModel viewModel)
        {
            viewModel.CancelFramePreview();
        }
    }
    private async Task CommitSeekAsync()
    {
        if (DataContext is PlayerViewModel viewModel)
        {
            await viewModel.CommitSeekAsync();
        }
    }

    private static bool IsSeekKey(Key key)
        => key is Key.Left
            or Key.Right
            or Key.Up
            or Key.Down
            or Key.PageUp
            or Key.PageDown
            or Key.Home
            or Key.End;

    public void Dispose()
    {
        _controlBarTimer.Stop();
        _controlBarTimer.Tick -= ControlBarTimer_Tick;
        PreviewMouseMove -= PlayerView_PreviewMouseMove;
        PreviewMouseDown -= PlayerView_PreviewMouseDown;
        OverlayRoot.PreviewMouseMove -= PlayerView_PreviewMouseMove;
        OverlayRoot.PreviewMouseDown -= PlayerView_PreviewMouseDown;
        Loaded -= PlayerView_Loaded;
        Unloaded -= PlayerView_Unloaded;
        VideoView.Dispose();
    }
}
