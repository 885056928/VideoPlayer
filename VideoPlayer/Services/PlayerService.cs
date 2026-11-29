using System.IO;
using System.Windows.Interop;
using LibVLCSharp.Shared;
using Serilog;
using VideoPlayer.Enums;
using VideoPlayer.Helpers;
using VideoPlayer.Interfaces;
using VideoPlayer.Models;
using VideoPlayer.Models.Events;

namespace VideoPlayer.Services;

public sealed class PlayerService : IPlayerService
{
    private static readonly TimeSpan StartupFrameTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StartupFrameCheckInterval = TimeSpan.FromMilliseconds(30);
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly SemaphoreSlim _previewGate = new(1, 1);
    private readonly PlaybackStateMachine _stateMachine = new();
    private readonly object _stateSync = new();
    private readonly LibVLC _libVlc;
    private readonly MediaPlayer _mediaPlayer;
    private MediaPlayer? _previewPlayer;
    private Media? _previewMedia;
    private string? _previewMediaPath;
    private System.Windows.Window? _previewWindow;
    private EventHandler<EventArgs>? _openingHandler;
    private EventHandler<EventArgs>? _playingHandler;
    private EventHandler<EventArgs>? _pausedHandler;
    private EventHandler<EventArgs>? _stoppedHandler;
    private EventHandler<EventArgs>? _endReachedHandler;
    private EventHandler<EventArgs>? _encounteredErrorHandler;
    private EventHandler<MediaPlayerLengthChangedEventArgs>? _lengthChangedHandler;
    private EventHandler<MediaParsedChangedEventArgs>? _mediaParsedChangedHandler;
    private EventHandler<MediaPlayerESAddedEventArgs>? _esAddedHandler;
    private EventHandler<MediaPlayerESDeletedEventArgs>? _esDeletedHandler;
    private EventHandler<MediaPlayerESSelectedEventArgs>? _esSelectedHandler;
    private Media? _media;
    private string? _mediaPath;
    private long _sessionId;
    private int _disposed;
    private int _volume;
    private bool _isMuted;
    private double _rate = 1.0;
    private long _lastTracksSessionId;
    private PlayerTrackInfo[] _lastTracks = [];
    private long _endedSessionId = -1;
    private long _failedSessionId = -1;
    private string? _externalSubtitlePath;
    private readonly HashSet<int> _externalSubtitleTrackIds = [];

    public PlayerService(
        IUiDispatcher dispatcher,
        ILogger logger,
        string[]? vlcOptions = null)
    {
        _dispatcher = dispatcher;
        _logger = logger;
        Core.Initialize();
        _libVlc = new LibVLC(vlcOptions ?? []);
        _mediaPlayer = new MediaPlayer(_libVlc);
        _volume = _mediaPlayer.Volume;
        _isMuted = _mediaPlayer.Mute;
        _rate = _mediaPlayer.Rate;
    }

    public MediaPlayer? MediaPlayer
    {
        get
        {
            _commandGate.Wait();
            try
            {
                return IsInitialized ? _mediaPlayer : null;
            }
            finally
            {
                _commandGate.Release();
            }
        }
    }

    public bool IsInitialized => Volatile.Read(ref _disposed) == 0;

    public bool HasMedia
    {
        get
        {
            _commandGate.Wait();
            try
            {
                return IsInitialized && HasMediaCore();
            }
            finally
            {
                _commandGate.Release();
            }
        }
    }

    public PlaybackSnapshot Snapshot
    {
        get
        {
            _commandGate.Wait();
            try
            {
                return CreateSnapshot();
            }
            finally
            {
                _commandGate.Release();
            }
        }
    }

    public event EventHandler<PlaybackStateChangedEventArgs>? StateChanged;
    public event EventHandler<MediaOpenedEventArgs>? MediaOpened;
    public event EventHandler<PlaybackFailedEventArgs>? PlaybackFailed;
    public event EventHandler<MediaParsedEventArgs>? MediaParsed;
    public event EventHandler<TracksChangedEventArgs>? TracksChanged;
    public event EventHandler<EndReachedEventArgs>? EndReached;

    public async Task<ServiceResult<MediaSessionInfo>> OpenAsync(
        OpenMediaRequest request,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult<MediaSessionInfo>.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            string path;
            try
            {
                path = PathHelper.NormalizePath(request.FilePath);
            }
            catch (Exception exception)
            {
                return ServiceResult<MediaSessionInfo>.Failure(
                    ErrorCode.InvalidPath,
                    "视频路径无效。",
                    request.FilePath,
                    exception);
            }

            if (!File.Exists(path))
            {
                return ServiceResult<MediaSessionInfo>.Failure(
                    ErrorCode.FileNotFound,
                    "视频文件不存在。",
                    path);
            }

            Media? newMedia = null;
            var sessionId = 0L;
            try
            {
                newMedia = new Media(_libVlc, new Uri(path));
                if (request.StartPaused)
                {
                    // 仍启动解码来显示恢复位置的画面，由 VLC 在开始时进入暂停，避免先播放一段。
                    newMedia.AddOption(":start-paused");
                }

                if (request.StartPosition > TimeSpan.Zero)
                {
                    newMedia.AddOption(
                        ":start-time=" + request.StartPosition.TotalSeconds.ToString(
                            System.Globalization.CultureInfo.InvariantCulture));
                }

                StopAndResetCurrentSession();
                UnsubscribeMediaPlayerEvents();
                _mediaPlayer.Media = null;
                _media?.Dispose();
                _media = null;
                _mediaPath = null;
                _externalSubtitlePath = null;
                _externalSubtitleTrackIds.Clear();
                _lastTracksSessionId = -1;
                _lastTracks = [];
                sessionId = NextSessionId();
                _endedSessionId = -1;
                _failedSessionId = -1;
                _media = newMedia;
                _mediaPath = path;
                newMedia = null;
                BindMediaPlayerEvents(sessionId);
                _mediaPlayer.Media = _media;
                TryAttachExternalSubtitle(request.ExternalSubtitlePath);
                // Each new media starts unmuted; volume and rate remain user preferences.
                _isMuted = false;
                ApplyPlaybackSettingsCore();
                Transition(PlaybackState.Opening, sessionId);
                PostMediaOpened(sessionId, path);

                if ((request.AutoPlay || request.StartPaused) && !_mediaPlayer.Play())
                {
                    Transition(PlaybackState.Error, sessionId);
                    RaiseFailure(
                        sessionId,
                        ErrorCode.InvalidState,
                        "无法开始播放。",
                        null);
                    return ServiceResult<MediaSessionInfo>.Failure(
                        ErrorCode.InvalidState,
                        "无法开始播放。",
                        "MediaPlayer.Play returned false.");
                }

                if (request.StartPaused)
                {
                    await PreparePausedFrameAsync(_media, request.StartPosition, cancellationToken).ConfigureAwait(false);
                }

                return ServiceResult<MediaSessionInfo>.Success(
                    new MediaSessionInfo(
                        sessionId,
                        path,
                        request.AutoPlay,
                        request.StartPosition,
                        DateTimeOffset.UtcNow));
            }
            finally
            {
                newMedia?.Dispose();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 新的打开请求会取消旧的启动准备，不把正常替换报告成播放失败。
            throw;
        }
        catch (Exception exception)
        {
            var sessionId = GetCurrentSessionId();
            _logger.Error(exception, "Failed to open media {Path}", request.FilePath);
            RaiseFailure(sessionId, ErrorCode.Unknown, "无法打开视频。", exception);
            return ServiceResult<MediaSessionInfo>.Failure(
                ErrorCode.Unknown,
                "无法打开视频。",
                request.FilePath,
                exception);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private async Task PreparePausedFrameAsync(Media media, TimeSpan position, CancellationToken cancellationToken)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        if (!await WaitForStartupFrameStateAsync(
            () => _mediaPlayer.State == VLCState.Paused && (position <= TimeSpan.Zero || _mediaPlayer.IsSeekable),
            elapsed, cancellationToken).ConfigureAwait(false))
        {
            _logger.Debug("The startup video did not become ready while paused.");
            return;
        }

        // 暂停启动可能没有已解码画面，先定位并静音解码，出现首帧后立即暂停。
        if (position > TimeSpan.Zero)
        {
            _mediaPlayer.Time = (long)position.TotalMilliseconds;
        }

        _mediaPlayer.Mute = true;
        try
        {
            if (!_mediaPlayer.Play())
            {
                _logger.Warning("Could not decode a paused startup frame.");
                return;
            }

            if (!await WaitForStartupFrameStateAsync(
                () => media.Statistics.DisplayedPictures > 0,
                elapsed, cancellationToken).ConfigureAwait(false))
            {
                _logger.Debug("The startup video did not display a frame before the deadline.");
            }
        }
        finally
        {
            _mediaPlayer.SetPause(true);
            await WaitForStartupFrameStateAsync(() => _mediaPlayer.State == VLCState.Paused,
                System.Diagnostics.Stopwatch.StartNew(), CancellationToken.None).ConfigureAwait(false);
            _mediaPlayer.Mute = _isMuted;
        }
    }

    private async Task<bool> WaitForStartupFrameStateAsync(
        Func<bool> ready,
        System.Diagnostics.Stopwatch elapsed,
        CancellationToken cancellationToken)
    {
        while (!ready())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (elapsed.Elapsed >= StartupFrameTimeout
                || _mediaPlayer.State is VLCState.Error or VLCState.Ended or VLCState.Stopped)
            {
                return false;
            }

            await Task.Delay(StartupFrameCheckInterval, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    public async Task<ServiceResult> PlayAsync(
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            if (!HasMediaCore())
            {
                return ServiceResult.Failure(
                    ErrorCode.InvalidState,
                    "没有可播放的视频。",
                    "No media");
            }

            var sessionId = GetCurrentSessionId();
            if (_mediaPlayer.Play())
            {
                return ServiceResult.Success();
            }

            Transition(PlaybackState.Error, sessionId);
            RaiseFailure(
                sessionId,
                ErrorCode.InvalidState,
                "无法开始播放。",
                null);
            return ServiceResult.Failure(
                ErrorCode.InvalidState,
                "无法开始播放。",
                "MediaPlayer.Play returned false.");
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> PauseAsync(
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            if (_stateMachine.Current != PlaybackState.Playing)
            {
                return ServiceResult.Failure(
                    ErrorCode.InvalidState,
                    "当前没有正在播放的视频。",
                    "Pause rejected.");
            }

            _mediaPlayer.Pause();
            return ServiceResult.Success();
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> StopAsync(
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Success();
            }

            var sessionId = GetCurrentSessionId();
            _mediaPlayer.Stop();
            Transition(PlaybackState.Stopped, sessionId);
            return ServiceResult.Success();
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> SeekAsync(
        TimeSpan position,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            if (!HasMediaCore())
            {
                return ServiceResult.Failure(ErrorCode.InvalidState, "没有可播放的视频。", "No media");
            }

            if (!_mediaPlayer.IsSeekable || _mediaPlayer.Length <= 0)
            {
                return ServiceResult.Failure(ErrorCode.SeekNotAvailable, "当前视频不支持跳转。", "Not seekable");
            }

            var target = PlaybackMath.ClampPosition(
                position,
                TimeSpan.FromMilliseconds(_mediaPlayer.Length));
            _mediaPlayer.Time = (long)target.TotalMilliseconds;
            return ServiceResult.Success();
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> SetVolumeAsync(
        int volume,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            _volume = PlaybackMath.ClampVolume(volume);
            _mediaPlayer.Volume = _volume;
            return ServiceResult.Success();
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> SetMuteAsync(
        bool isMuted,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            _isMuted = isMuted;
            _mediaPlayer.Mute = _isMuted;
            return ServiceResult.Success();
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> SetRateAsync(
        double rate,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            _rate = PlaybackMath.ClampRate(rate);
            _mediaPlayer.SetRate((float)_rate);
            return ServiceResult.Success();
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult<IReadOnlyList<PlayerTrackInfo>>> GetTracksAsync(
        PlayerTrackType type,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult<IReadOnlyList<PlayerTrackInfo>>.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            return ServiceResult<IReadOnlyList<PlayerTrackInfo>>.Success(
                GetTracksCore(type));
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> SelectAudioTrackAsync(
        int trackId,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            var result = _mediaPlayer.SetAudioTrack(trackId)
                ? ServiceResult.Success()
                : ServiceResult.Failure(
                    ErrorCode.TrackNotFound,
                    "音轨不可用。",
                    $"Track {trackId}");
            if (result.IsSuccess)
            {
                PublishCurrentTracks();
            }

            return result;
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> SelectSubtitleTrackAsync(
        int? trackId,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            var result = _mediaPlayer.SetSpu(trackId ?? -1)
                ? ServiceResult.Success()
                : ServiceResult.Failure(
                    ErrorCode.TrackNotFound,
                    "字幕轨不可用。",
                    $"Track {trackId}");
            if (result.IsSuccess)
            {
                PublishCurrentTracks();
            }

            return result;
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> AddExternalSubtitleAsync(
        string filePath,
        bool select,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            string uri;
            try
            {
                var path = PathHelper.NormalizePath(filePath);
                if (!File.Exists(path))
                {
                    return ServiceResult.Failure(
                        ErrorCode.SubtitleNotFound,
                        "字幕加载失败。",
                        filePath);
                }

                uri = new Uri(path).AbsoluteUri;
            }
            catch (Exception exception)
            {
                return ServiceResult.Failure(
                    ErrorCode.SubtitleNotFound,
                    "字幕加载失败。",
                    filePath,
                    exception);
            }

            _externalSubtitlePath = filePath;
            var result = _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, uri, select)
                ? ServiceResult.Success()
                : ServiceResult.Failure(
                    ErrorCode.SubtitleNotFound,
                    "字幕加载失败。",
                    filePath);
            if (result.IsSuccess)
            {
                PublishCurrentTracks();
            }

            return result;
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<ServiceResult> TakeSnapshotAsync(
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsInitialized)
            {
                return ServiceResult.Failure(
                    ErrorCode.PlayerNotInitialized,
                    "播放器未初始化。",
                    "PlayerService is disposed.");
            }

            if (_mediaPlayer.VideoTrackCount <= 0)
            {
                return ServiceResult.Failure(
                    ErrorCode.InvalidState,
                    "当前没有可截图画面。",
                    "No video track");
            }

            if (string.IsNullOrWhiteSpace(outputPath))
            {
                return ServiceResult.Failure(
                    ErrorCode.SnapshotFailed,
                    "截图失败。",
                    "Snapshot output path is empty.");
            }

            try
            {
                var success = _mediaPlayer.TakeSnapshot(0, outputPath, 0, 0);
                return success
                    ? ServiceResult.Success()
                    : ServiceResult.Failure(
                        ErrorCode.SnapshotFailed,
                        "截图失败。",
                        outputPath);
            }
            catch (Exception exception)
            {
                return ServiceResult.Failure(
                    ErrorCode.SnapshotFailed,
                    "截图失败。",
                    outputPath,
                    exception);
            }
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public Task<ServiceResult<string>> CapturePreviewFrameAsync(
        string mediaPath,
        TimeSpan position,
        string outputPath,
        CancellationToken cancellationToken = default)
        => Task.Run(
            () => CapturePreviewFrameCoreAsync(
                mediaPath,
                position,
                outputPath,
                cancellationToken),
            cancellationToken);

    private async Task<ServiceResult<string>> CapturePreviewFrameCoreAsync(
        string mediaPath,
        TimeSpan position,
        string outputPath,
        CancellationToken cancellationToken)
    {
        await _previewGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsInitialized || !File.Exists(mediaPath) || string.IsNullOrWhiteSpace(outputPath))
            {
                return ServiceResult<string>.Failure(
                    ErrorCode.InvalidState,
                    string.Empty,
                    "Frame preview request is invalid.");
            }

            await EnsurePreviewPlayerAsync(cancellationToken).ConfigureAwait(false);
            var previewPlayer = _previewPlayer;
            if (previewPlayer is null)
            {
                return ServiceResult<string>.Failure(
                    ErrorCode.PlayerNotInitialized,
                    string.Empty,
                    "Preview player is unavailable.");
            }

            var normalizedPath = PathHelper.NormalizePath(mediaPath);
            var isSameMedia = string.Equals(
                _previewMediaPath,
                normalizedPath,
                StringComparison.OrdinalIgnoreCase);
            if (!isSameMedia)
            {
                try
                {
                    previewPlayer.Stop();
                }
                catch
                {
                    // Replacing preview media must not affect the main player.
                }

                _previewMedia?.Dispose();
                _previewMedia = new Media(_libVlc, new Uri(normalizedPath));
                _previewMedia.AddOption(":no-audio");
                previewPlayer.Media = _previewMedia;
                _previewMediaPath = normalizedPath;
            }

            var needsStart = !isSameMedia
                || previewPlayer.State is VLCState.Stopped or VLCState.Ended or VLCState.Error;
            if (needsStart)
            {
                var playing = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var voutReady = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler<EventArgs>? playingHandler = null;
                EventHandler<MediaPlayerVoutEventArgs>? voutHandler = null;
                playingHandler = (_, _) => playing.TrySetResult();
                voutHandler = (_, _) => voutReady.TrySetResult();
                previewPlayer.Playing += playingHandler;
                previewPlayer.Vout += voutHandler;
                try
                {
                    if (!previewPlayer.Play())
                    {
                        return ServiceResult<string>.Failure(
                            ErrorCode.SnapshotFailed,
                            string.Empty,
                            "Preview player could not start.");
                    }

                    await playing.Task
                        .WaitAsync(TimeSpan.FromSeconds(3), cancellationToken)
                        .ConfigureAwait(false);
                    if (previewPlayer.VoutCount == 0)
                    {
                        await voutReady.Task
                            .WaitAsync(TimeSpan.FromSeconds(3), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    previewPlayer.Playing -= playingHandler;
                    previewPlayer.Vout -= voutHandler;
                }
            }

            if (!previewPlayer.IsSeekable)
            {
                return ServiceResult<string>.Failure(
                    ErrorCode.SeekNotAvailable,
                    string.Empty,
                    "Media is not seekable.");
            }

            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            previewPlayer.Time = (long)position.TotalMilliseconds;
            await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            if (!previewPlayer.TakeSnapshot(0, outputPath, 0, 0))
            {
                return ServiceResult<string>.Failure(
                    ErrorCode.SnapshotFailed,
                    string.Empty,
                    "TakeSnapshot returned false: " + outputPath);
            }

            await WaitForPreviewFileAsync(outputPath, cancellationToken).ConfigureAwait(false);
            return File.Exists(outputPath) && new FileInfo(outputPath).Length > 0
                ? ServiceResult<string>.Success(outputPath)
                : ServiceResult<string>.Failure(
                    ErrorCode.SnapshotFailed,
                    string.Empty,
                    "Preview file was not written: " + outputPath);
        }
        catch (OperationCanceledException exception)
        {
            return ServiceResult<string>.Failure(
                ErrorCode.Cancelled,
                string.Empty,
                "Frame preview was cancelled.",
                exception);
        }
        catch (Exception exception)
        {
            return ServiceResult<string>.Failure(
                ErrorCode.SnapshotFailed,
                string.Empty,
                "Frame preview failed.",
                exception);
        }
        finally
        {
            try
            {
                if (_previewPlayer?.State == VLCState.Playing)
                {
                    _previewPlayer.Pause();
                }
            }
            catch
            {
                // Preview cleanup must not affect the main player.
            }

            _previewGate.Release();
        }
    }
    private async Task EnsurePreviewPlayerAsync(CancellationToken cancellationToken)
    {
        if (_previewPlayer is not null)
        {
            return;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            if (_previewPlayer is not null)
            {
                return;
            }

            var previewWindow = new System.Windows.Window
            {
                Title = "VideoPlayerFramePreview",
                Width = 320,
                Height = 180,
                Left = -32000,
                Top = -32000,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStyle = System.Windows.WindowStyle.None,
                ResizeMode = System.Windows.ResizeMode.NoResize,
                Background = System.Windows.Media.Brushes.Black
            };
            previewWindow.Show();
            _previewWindow = previewWindow;
            _previewPlayer = new MediaPlayer(_libVlc)
            {
                Hwnd = new WindowInteropHelper(previewWindow).Handle
            };
        }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task WaitForPreviewFileAsync(
        string outputPath,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
            {
                return;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ServiceResult> ReleasePreviewMediaAsync(string filePath)
    {
        await _previewGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_previewPlayer is not { } player
                || !string.Equals(_previewMediaPath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                return ServiceResult.Success();
            }

            // 预览播放器会复用媒体，主播放器停止后它仍可能占用同一个文件。
            player.Stop();
            player.Media = null;
            _previewMedia?.Dispose();
            _previewMedia = null;
            _previewMediaPath = null;
            return ServiceResult.Success();
        }
        catch (Exception exception)
        {
            _logger.Warning(exception, "Failed to release preview media {Path}.", filePath);
            return ServiceResult.Failure(ErrorCode.InvalidState, "未能释放视频预览占用的文件。", filePath, exception);
        }
        finally
        {
            _previewGate.Release();
        }
    }

    private async Task DisposePreviewPlayerAsync()
    {
        await _previewGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var player = Interlocked.Exchange(ref _previewPlayer, null);
            var media = Interlocked.Exchange(ref _previewMedia, null);
            _previewMediaPath = null;
            var previewWindow = Interlocked.Exchange(ref _previewWindow, null);
            if (player is not null)
            {
                try
                {
                    player.Stop();
                }
                catch
                {
                    // Preview cleanup must not affect main playback disposal.
                }

                player.Dispose();
            }

            media?.Dispose();
            if (previewWindow is not null)
            {
                await _dispatcher.InvokeAsync(previewWindow.Close).ConfigureAwait(false);
            }
        }
        finally
        {
            _previewGate.Release();
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (!IsInitialized)
        {
            return;
        }

        await _commandGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await DisposePreviewPlayerAsync().ConfigureAwait(false);
            UnsubscribeMediaPlayerEvents();
            StateChanged = null;
            MediaParsed = null;
            TracksChanged = null;
            MediaOpened = null;
            PlaybackFailed = null;
            EndReached = null;
            DisposePlayerSafely();
        }
        finally
        {
            _commandGate.Release();
        }
    }

    internal void HandleMediaEvent(long sessionId, PlaybackState state)
    {
        if (!IsCurrentSession(sessionId))
        {
            return;
        }

        try
        {
            Transition(state, sessionId);
        }
        catch (Exception exception)
        {
            HandleCallbackFailure(sessionId, exception);
        }
    }

    private void StopAndResetCurrentSession()
    {
        var sessionId = GetCurrentSessionId();
        if (sessionId <= 0 && _media is null)
        {
            return;
        }

        var state = GetCurrentState();
        try
        {
            _mediaPlayer.Stop();
        }
        catch (Exception exception)
        {
            TryLogCallbackFailure(
                exception,
                "Failed to stop the previous media session {MediaSessionId}.",
                sessionId);
        }

        if (state is PlaybackState.Opening or PlaybackState.Playing or PlaybackState.Paused)
        {
            Transition(PlaybackState.Stopped, sessionId);
        }
    }

    private void PublishCurrentTracks()
    {
        var sessionId = GetCurrentSessionId();
        if (sessionId <= 0 || !IsCurrentSession(sessionId))
        {
            return;
        }

        _lastTracksSessionId = -1;
        RaiseTracksChanged(sessionId, GetAllTracksCore());
    }

    private bool TryMarkEnded(long sessionId)
    {
        lock (_stateSync)
        {
            if (_endedSessionId == sessionId)
            {
                return false;
            }

            _endedSessionId = sessionId;
            return true;
        }
    }

    private bool TryMarkFailed(long sessionId)
    {
        lock (_stateSync)
        {
            if (_failedSessionId == sessionId)
            {
                return false;
            }

            _failedSessionId = sessionId;
            return true;
        }
    }

    private PlaybackState GetCurrentState()
    {
        lock (_stateSync)
        {
            return _stateMachine.Current;
        }
    }

    internal void HandleEndReached(long sessionId)
    {
        if (!IsCurrentSession(sessionId) || !TryMarkEnded(sessionId))
        {
            return;
        }

        try
        {
            Transition(PlaybackState.Ended, sessionId);
            if (!IsCurrentSession(sessionId))
            {
                return;
            }

            var filePath = GetMediaPath() ?? string.Empty;
            _dispatcher.Post(() =>
            {
                if (!IsCurrentSession(sessionId))
                {
                    return;
                }

                EndReached?.Invoke(
                    this,
                    new EndReachedEventArgs
                    {
                        MediaSessionId = sessionId,
                        FilePath = filePath,
                        OccurredAtUtc = DateTimeOffset.UtcNow
                    });
            });
        }
        catch (Exception exception)
        {
            HandleCallbackFailure(sessionId, exception);
        }
    }

    internal void HandleMediaError(long sessionId)
    {
        if (!IsCurrentSession(sessionId))
        {
            return;
        }

        try
        {
            Transition(PlaybackState.Error, sessionId);
            RaiseFailure(sessionId, ErrorCode.UnsupportedMedia, "视频无法播放。", null);
        }
        catch (Exception exception)
        {
            HandleCallbackFailure(sessionId, exception);
        }
    }

    internal void HandleLengthChanged(long sessionId, long length)
    {
        if (!IsCurrentSession(sessionId))
        {
            return;
        }

        PostMediaParsed(
            sessionId,
            TimeSpan.FromMilliseconds(Math.Max(0, length)));
    }

    internal void HandleMediaParsedChanged(long sessionId, MediaParsedStatus status)
    {
        if (status != MediaParsedStatus.Done || !IsCurrentSession(sessionId))
        {
            return;
        }

        PostMediaParsed(sessionId, null);
    }

    private void PostMediaParsed(long sessionId, TimeSpan? duration)
    {
        try
        {
            _dispatcher.Post(() =>
            {
                if (!IsCurrentSession(sessionId))
                {
                    return;
                }

                try
                {
                    var tracks = GetAllTracksCore();
                    var args = new MediaParsedEventArgs
                    {
                        MediaSessionId = sessionId,
                        Duration = duration ?? GetDuration(),
                        HasVideo = _mediaPlayer.VideoTrackCount > 0,
                        HasAudio = _mediaPlayer.AudioTrackCount > 0,
                        Tracks = tracks
                    };
                    try
                    {
                        MediaParsed?.Invoke(this, args);
                    }
                    catch (Exception exception)
                    {
                        TryLogCallbackFailure(
                            exception,
                            "Failed to publish media parsed details for session {MediaSessionId}.",
                            sessionId);
                    }

                    RaiseTracksChanged(sessionId, tracks);
                }
                catch (Exception exception)
                {
                    TryLogCallbackFailure(
                        exception,
                        "Failed to collect parsed media details for session {MediaSessionId}.",
                        sessionId);
                }
            });
        }
        catch (Exception exception)
        {
            TryLogCallbackFailure(
                exception,
                "Failed to dispatch media parsed details for session {MediaSessionId}.",
                sessionId);
        }
    }

    private void RaiseTracksChanged(
        long sessionId,
        IReadOnlyList<PlayerTrackInfo> tracks)
    {
        if (!IsCurrentSession(sessionId))
        {
            return;
        }

        var snapshot = tracks.ToArray();
        lock (_stateSync)
        {
            if (_lastTracksSessionId == sessionId
                && _lastTracks.SequenceEqual(snapshot))
            {
                return;
            }

            _lastTracksSessionId = sessionId;
            _lastTracks = snapshot;
        }

        try
        {
            TracksChanged?.Invoke(
                this,
                new TracksChangedEventArgs
                {
                    MediaSessionId = sessionId,
                    Tracks = snapshot
                });
        }
        catch (Exception exception)
        {
            TryLogCallbackFailure(
                exception,
                "Failed to publish track changes for session {MediaSessionId}.",
                sessionId);
        }
    }

    private PlayerTrackInfo[] GetTracksCore(PlayerTrackType type)
    {
        if (type == PlayerTrackType.Audio)
        {
            return _mediaPlayer.AudioTrackDescription
                .Select(track => new PlayerTrackInfo(
                    PlayerTrackType.Audio,
                    track.Id,
                    track.Name ?? $"音轨 {track.Id}",
                    track.Name ?? "und",
                    track.Id == _mediaPlayer.AudioTrack,
                    false))
                .ToArray();
        }

        return _mediaPlayer.SpuDescription
            .Select(track => new PlayerTrackInfo(
                PlayerTrackType.Subtitle,
                track.Id,
                track.Name ?? $"字幕 {track.Id}",
                track.Name ?? "und",
                track.Id == _mediaPlayer.Spu,
                IsExternalSubtitleTrack(track)))
            .ToArray();
    }

    private bool IsExternalSubtitleTrack(LibVLCSharp.Shared.Structures.TrackDescription track)
    {
        lock (_stateSync)
        {
            if (_externalSubtitleTrackIds.Contains(track.Id))
            {
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(_externalSubtitlePath))
        {
            return false;
        }

        var externalName = Path.GetFileNameWithoutExtension(_externalSubtitlePath);
        return !string.IsNullOrWhiteSpace(externalName)
            && !string.IsNullOrWhiteSpace(track.Name)
            && track.Name.Contains(externalName, StringComparison.OrdinalIgnoreCase);
    }

    private PlayerTrackInfo[] GetAllTracksCore()
    {
        return
        [
            .. GetTracksCore(PlayerTrackType.Audio),
            .. GetTracksCore(PlayerTrackType.Subtitle)
        ];
    }

    private void TryAttachExternalSubtitle(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var path = PathHelper.NormalizePath(filePath);
            if (!File.Exists(path))
            {
                _logger.Warning(
                    "External subtitle does not exist: {SubtitlePath}",
                    path);
                return;
            }

            _externalSubtitlePath = path;
            if (!_mediaPlayer.AddSlave(
                    MediaSlaveType.Subtitle,
                    new Uri(path).AbsoluteUri,
                    select: true))
            {
                _logger.Warning(
                    "LibVLC rejected external subtitle: {SubtitlePath}",
                    path);
            }
        }
        catch (Exception exception)
        {
            TryLogCallbackFailure(
                exception,
                "Failed to attach external subtitle for session {MediaSessionId}.",
                GetCurrentSessionId());
        }
    }

    private void BindMediaPlayerEvents(long sessionId)
    {
        _openingHandler = (_, _) => HandleMediaEvent(sessionId, PlaybackState.Opening);
        _playingHandler = (_, _) => HandleMediaEvent(sessionId, PlaybackState.Playing);
        _pausedHandler = (_, _) => HandleMediaEvent(sessionId, PlaybackState.Paused);
        _stoppedHandler = (_, _) => HandleMediaEvent(sessionId, PlaybackState.Stopped);
        _endReachedHandler = (_, _) => HandleEndReached(sessionId);
        _encounteredErrorHandler = (_, _) => HandleMediaError(sessionId);
        _lengthChangedHandler = (_, e) => HandleLengthChanged(sessionId, e.Length);
        _mediaParsedChangedHandler = (_, e) => HandleMediaParsedChanged(sessionId, e.ParsedStatus);
        _esAddedHandler = (_, e) => HandleEsChanged(sessionId, e.Type, e.Id, added: true);
        _esDeletedHandler = (_, e) => HandleEsChanged(sessionId, e.Type, e.Id, added: false);
        _esSelectedHandler = (_, e) => HandleEsChanged(sessionId, e.Type, e.Id, added: null);

        _mediaPlayer.Opening += _openingHandler;
        _mediaPlayer.Playing += _playingHandler;
        _mediaPlayer.Paused += _pausedHandler;
        _mediaPlayer.Stopped += _stoppedHandler;
        _mediaPlayer.EndReached += _endReachedHandler;
        _mediaPlayer.EncounteredError += _encounteredErrorHandler;
        _mediaPlayer.LengthChanged += _lengthChangedHandler;
        _mediaPlayer.ESAdded += _esAddedHandler;
        _mediaPlayer.ESDeleted += _esDeletedHandler;
        _mediaPlayer.ESSelected += _esSelectedHandler;
        _media!.ParsedChanged += _mediaParsedChangedHandler;
    }

    private void HandleEsChanged(
        long sessionId,
        TrackType type,
        int trackId,
        bool? added)
    {
        if (!IsCurrentSession(sessionId))
        {
            return;
        }

        if (added == true && type == TrackType.Text && _externalSubtitlePath is not null)
        {
            lock (_stateSync)
            {
                _externalSubtitleTrackIds.Add(trackId);
            }
        }
        else if (added == false && type == TrackType.Text)
        {
            lock (_stateSync)
            {
                _externalSubtitleTrackIds.Remove(trackId);
            }
        }

        try
        {
            _dispatcher.Post(() =>
            {
                if (!IsCurrentSession(sessionId))
                {
                    return;
                }

                _lastTracksSessionId = -1;
                RaiseTracksChanged(sessionId, GetAllTracksCore());
            });
        }
        catch (Exception exception)
        {
            TryLogCallbackFailure(
                exception,
                "Failed to refresh tracks for media session {MediaSessionId}.",
                sessionId);
        }
    }

    private void UnsubscribeMediaPlayerEvents()
    {
        if (_openingHandler is not null)
        {
            _mediaPlayer.Opening -= _openingHandler;
        }

        if (_playingHandler is not null)
        {
            _mediaPlayer.Playing -= _playingHandler;
        }

        if (_pausedHandler is not null)
        {
            _mediaPlayer.Paused -= _pausedHandler;
        }

        if (_stoppedHandler is not null)
        {
            _mediaPlayer.Stopped -= _stoppedHandler;
        }

        if (_endReachedHandler is not null)
        {
            _mediaPlayer.EndReached -= _endReachedHandler;
        }

        if (_encounteredErrorHandler is not null)
        {
            _mediaPlayer.EncounteredError -= _encounteredErrorHandler;
        }

        if (_lengthChangedHandler is not null)
        {
            _mediaPlayer.LengthChanged -= _lengthChangedHandler;
        }

        if (_mediaParsedChangedHandler is not null && _media is not null)
        {
            _media.ParsedChanged -= _mediaParsedChangedHandler;
        }

        if (_esAddedHandler is not null)
        {
            _mediaPlayer.ESAdded -= _esAddedHandler;
        }

        if (_esDeletedHandler is not null)
        {
            _mediaPlayer.ESDeleted -= _esDeletedHandler;
        }

        if (_esSelectedHandler is not null)
        {
            _mediaPlayer.ESSelected -= _esSelectedHandler;
        }

        _openingHandler = null;
        _playingHandler = null;
        _pausedHandler = null;
        _stoppedHandler = null;
        _endReachedHandler = null;
        _encounteredErrorHandler = null;
        _lengthChangedHandler = null;
        _mediaParsedChangedHandler = null;
        _esAddedHandler = null;
        _esDeletedHandler = null;
        _esSelectedHandler = null;
    }

    private void DisposePlayerSafely()
    {
        TryDisposeNative(() => _mediaPlayer.Stop(), "stop MediaPlayer");
        TryDisposeNative(() => _mediaPlayer.Dispose(), "dispose MediaPlayer");
        TryDisposeNative(() => _media?.Dispose(), "dispose Media");
        _media = null;
        _mediaPath = null;
        TryDisposeNative(() => _libVlc.Dispose(), "dispose LibVLC");
    }

    private void TryDisposeNative(Action action, string operation)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            try
            {
                _logger.Error(exception, "Failed to {Operation}.", operation);
            }
            catch
            {
                // Native disposal must continue even if logging fails.
            }
        }
    }

    private void Transition(PlaybackState next, long sessionId)
    {
        if (!IsCurrentSession(sessionId))
        {
            return;
        }

        PlaybackState oldState;
        string? reason;
        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed) != 0 || _sessionId != sessionId)
            {
                return;
            }

            if (!_stateMachine.TryTransition(next, out oldState, out reason))
            {
                _logger.Debug("Ignored state transition: {Reason}", reason);
                return;
            }
        }

        PostStateChanged(sessionId, oldState, next);
    }

    private void PostStateChanged(
        long sessionId,
        PlaybackState oldState,
        PlaybackState newState)
    {
        _dispatcher.Post(() =>
        {
            if (!IsCurrentSession(sessionId))
            {
                return;
            }

            StateChanged?.Invoke(
                this,
                new PlaybackStateChangedEventArgs
                {
                    MediaSessionId = sessionId,
                    OldState = oldState,
                    NewState = newState,
                    OccurredAtUtc = DateTimeOffset.UtcNow
                });
        });
    }

    private void PostMediaOpened(long sessionId, string path)
    {
        _dispatcher.Post(() =>
        {
            if (!IsCurrentSession(sessionId))
            {
                return;
            }

            MediaOpened?.Invoke(
                this,
                new MediaOpenedEventArgs
                {
                    MediaSessionId = sessionId,
                    FilePath = path,
                    OccurredAtUtc = DateTimeOffset.UtcNow
                });
        });
    }

    private void RaiseFailure(
        long sessionId,
        ErrorCode code,
        string message,
        Exception? exception)
    {
        if (!IsCurrentSession(sessionId) || !TryMarkFailed(sessionId))
        {
            return;
        }

        try
        {
            _dispatcher.Post(() =>
            {
                if (!IsCurrentSession(sessionId))
                {
                    return;
                }

                PlaybackFailed?.Invoke(
                    this,
                    new PlaybackFailedEventArgs
                    {
                        MediaSessionId = sessionId,
                        ErrorCode = code,
                        UserMessage = message,
                        TechnicalMessage = exception?.Message ?? message,
                        Exception = exception
                    });
            });
        }
        catch (Exception dispatchException)
        {
            TryLogCallbackFailure(
                dispatchException,
                "Failed to publish playback failure for media session {MediaSessionId}.",
                sessionId);
        }
    }

    private void HandleCallbackFailure(long sessionId, Exception exception)
    {
        if (!IsCurrentSession(sessionId))
        {
            return;
        }

        TryLogCallbackFailure(
            exception,
            "VLC callback failed for media session {MediaSessionId}.",
            sessionId);

        try
        {
            RaiseFailure(
                sessionId,
                ErrorCode.Unknown,
                "播放器事件处理失败。",
                exception);
        }
        catch (Exception failureException)
        {
            TryLogCallbackFailure(
                failureException,
                "Failed to publish VLC callback failure for media session {MediaSessionId}.",
                sessionId);
        }
    }

    private void TryLogCallbackFailure(
        Exception exception,
        string messageTemplate,
        long sessionId)
    {
        try
        {
            _logger.Error(exception, messageTemplate, sessionId);
        }
        catch
        {
            // VLC callbacks must never observe managed logging failures.
        }
    }

    private PlaybackSnapshot CreateSnapshot()
    {
        if (!IsInitialized)
        {
            return CreateDefaultSnapshot();
        }

        long sessionId;
        PlaybackState state;
        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return CreateDefaultSnapshot();
            }

            sessionId = _sessionId;
            state = _stateMachine.Current;
        }

        return new PlaybackSnapshot(
            sessionId,
            state,
            GetMediaPath(),
            GetPosition(),
            GetDuration(),
            _volume,
            _isMuted,
            _rate,
            _mediaPlayer.IsSeekable,
            _mediaPlayer.VideoTrackCount > 0,
            _mediaPlayer.AudioTrackCount > 0,
            DateTimeOffset.UtcNow);
    }

    private static PlaybackSnapshot CreateDefaultSnapshot()
    {
        return new PlaybackSnapshot(
            0,
            PlaybackState.None,
            null,
            TimeSpan.Zero,
            TimeSpan.Zero,
            0,
            false,
            1.0,
            false,
            false,
            false,
            DateTimeOffset.UtcNow);
    }

    private void ApplyPlaybackSettingsCore()
    {
        _mediaPlayer.Volume = _volume;
        _mediaPlayer.Mute = _isMuted;
        _mediaPlayer.SetRate((float)_rate);
    }

    private bool HasMediaCore()
    {
        using var media = _mediaPlayer.Media;
        return media is not null;
    }

    private string? GetMediaPath()
    {
        return _mediaPath;
    }

    private long NextSessionId()
    {
        lock (_stateSync)
        {
            return ++_sessionId;
        }
    }

    private long GetCurrentSessionId()
    {
        lock (_stateSync)
        {
            return _sessionId;
        }
    }

    private bool IsCurrentSession(long sessionId)
    {
        if (!IsInitialized)
        {
            return false;
        }

        lock (_stateSync)
        {
            return Volatile.Read(ref _disposed) == 0 && _sessionId == sessionId;
        }
    }

    private TimeSpan GetPosition()
    {
        var value = _mediaPlayer.Time;
        return value < 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(value);
    }

    private TimeSpan GetDuration()
    {
        var value = _mediaPlayer.Length;
        return value <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(value);
    }
}
