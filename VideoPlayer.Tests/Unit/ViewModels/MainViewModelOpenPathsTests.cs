using System.IO;
using VideoPlayer.Configuration;
using VideoPlayer.Enums;
using VideoPlayer.Interfaces;
using VideoPlayer.Models;
using VideoPlayer.Models.Events;
using VideoPlayer.Services;
using VideoPlayer.Tests.Fakes;
using VideoPlayer.ViewModels;
using Xunit;

namespace VideoPlayer.Tests.Unit.ViewModels;

public sealed class MainViewModelOpenPathsTests : IAsyncLifetime
{
    public MainViewModelOpenPathsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "VideoPlayer 启动测试 " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _player = new FakePlayerService(1);
        var playlist = new PlaylistService(new FileService());
        _settings = new FakeSettingsService();
        _history = new FakeHistoryService();
        var player = new PlayerViewModel(_player, playlist, _settings, new FakeDialogService(), historyService: _history);
        _viewModel = new MainViewModel(
            player,
            new PlaylistViewModel(playlist, new ImmediateUiDispatcher()),
            new VideoInfoViewModel(new MediaInfoService(_player)),
            _settings);
    }

    private readonly string _root;
    private readonly FakePlayerService _player;
    private readonly FakeHistoryService _history;
    private readonly FakeSettingsService _settings;
    private readonly MainViewModel _viewModel;

    [Fact]
    public async Task PlaylistSession_Reopen_RestoresFolderOrderAndPausedVideo()
    {
        var first = CreateFile("01.mp4");
        var second = CreateFile("02.mp4");
        var third = CreateFile("10.mp4");
        await _viewModel.RestorePlaylistAsync();
        await _viewModel.AddPathsAndPlayFirstAsync([_root]);
        await _viewModel.Player.OpenAsync(second);
        var position = TimeSpan.FromMinutes(4);
        _viewModel.Player.PlaybackState = PlaybackState.Paused;
        _viewModel.Player.Position = position;
        Assert.True((await _viewModel.SavePlaylistSessionAsync()).IsSuccess);

        var configPaths = new AppPaths(_root);
        var stored = new SettingsService(configPaths);
        stored.Current.PlaylistSession = _settings.Current.PlaylistSession;
        Assert.True((await stored.SaveAsync()).IsSuccess);
        var reloadedSettings = new SettingsService(configPaths);
        Assert.True((await reloadedSettings.LoadAsync()).IsSuccess);

        var reopenedService = new PlaylistService(new FileService());
        var reopenedEngine = new FakePlayerService(7);
        await using var reopenedPlayer = new PlayerViewModel(reopenedEngine, reopenedService, reloadedSettings, new FakeDialogService());
        var reopened = new MainViewModel(reopenedPlayer, new PlaylistViewModel(reopenedService, new ImmediateUiDispatcher()),
            new VideoInfoViewModel(new MediaInfoService(reopenedEngine)), reloadedSettings);
        await reopened.RestorePlaylistAsync();
        await reopened.OpenStartupAsync([]);

        Assert.Equal(new[] { first, second, third }, reopened.Playlist.Items.Select(x => x.FilePath));
        Assert.Equal(second, reopened.Playlist.SelectedItem?.FilePath);
        Assert.True(reopenedEngine.LastRequest?.StartPaused);
        Assert.Equal(position, reopenedEngine.LastRequest?.StartPosition);
        Assert.Equal(third, reopenedService.GetNext().Value?.FilePath);
    }

    [Fact]
    public async Task OpenStartup_WithSavedEmptyPlaylist_DoesNotBringBackClearedHistoryItem()
    {
        var file = CreateFile("旧视频.mp4");
        _history.LatestUnfinishedResult = ServiceResult<ResumeInfo?>.Success(
            new ResumeInfo(file, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(20), false, DateTimeOffset.UtcNow, 1));
        await _viewModel.RestorePlaylistAsync();
        await _viewModel.AddPathsAndPlayFirstAsync([file]);
        await _viewModel.Playlist.ClearAsync();
        Assert.True((await _viewModel.SavePlaylistSessionAsync()).IsSuccess);

        await _viewModel.RestorePlaylistAsync();
        await _viewModel.OpenStartupAsync([]);

        Assert.Empty(_viewModel.Playlist.Items);
        Assert.Equal(0, _history.LatestUnfinishedQueryCount);
        Assert.Equal(1, _player.OpenCount);
    }

    [Fact]
    public async Task SavePlaylistSession_WithRememberPositionDisabled_SavesQueueOnly()
    {
        var file = CreateFile("01.mp4");
        await _viewModel.RestorePlaylistAsync();
        await _viewModel.AddPathsAndPlayFirstAsync([file]);
        _viewModel.Player.PlaybackState = PlaybackState.Paused;
        _viewModel.Player.Position = TimeSpan.FromSeconds(30);
        _settings.Current.Player.RememberPosition = false;

        Assert.True((await _viewModel.SavePlaylistSessionAsync()).IsSuccess);

        var session = Assert.IsType<PlaylistSessionSettings>(_settings.Current.PlaylistSession);
        Assert.Equal(file, Assert.Single(session.Paths));
        Assert.Null(session.MediaPath);
        Assert.Equal(0, session.PositionTicks);
    }

    [Fact]
    public async Task OpenStartup_ExplicitFileAlreadyInRestoredPlaylist_StillPlaysIt()
    {
        var first = CreateFile("01.mp4");
        var second = CreateFile("02.mp4");
        _settings.Current.PlaylistSession = new PlaylistSessionSettings { Paths = [first, second], MediaPath = first };
        await _viewModel.RestorePlaylistAsync();

        await _viewModel.OpenStartupAsync([second]);

        Assert.Equal(2, _viewModel.Playlist.Items.Count);
        Assert.Equal(second, _player.LastRequest?.FilePath);
        Assert.True(_player.LastRequest?.AutoPlay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenStartup_ExplicitFolderWithRestoredFiles_PlaysFirstInNaturalOrder(bool allRestored)
    {
        var first = CreateFile("02.mp4");
        var second = CreateFile("10.mp4");
        _settings.Current.PlaylistSession = new PlaylistSessionSettings
        {
            Paths = allRestored ? [second, first] : [first]
        };
        await _viewModel.RestorePlaylistAsync();

        await _viewModel.OpenStartupAsync([_root]);

        Assert.Equal(2, _viewModel.Playlist.Items.Count);
        Assert.Equal(first, _player.LastRequest?.FilePath);
    }

    [Fact]
    public async Task OpenStartup_WithoutArguments_DisplaysUnfinishedVideoPausedAtSavedPosition()
    {
        var file = CreateFile("上次视频.mp4");
        var position = TimeSpan.FromSeconds(75);
        _history.LatestUnfinishedResult = ServiceResult<ResumeInfo?>.Success(
            new ResumeInfo(file, TimeSpan.FromMinutes(2), position, false, DateTimeOffset.UtcNow, 1));
        _player.SnapshotOverride = _player.Snapshot with { State = PlaybackState.Paused, MediaPath = file };

        await _viewModel.OpenStartupAsync([]);

        var request = Assert.IsType<OpenMediaRequest>(_player.LastRequest);
        Assert.Equal(file, request.FilePath);
        Assert.Equal(position, request.StartPosition);
        Assert.True(request.StartPaused);
        Assert.False(request.AutoPlay);
        Assert.Equal(PlaybackState.Paused, _viewModel.Player.PlaybackState);
        Assert.Equal(file, Assert.Single(_viewModel.Playlist.Items).FilePath);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task OpenStartup_WithExplicitFileOrResumeDisabled_DoesNotQueryLastVideo(
        bool passFile,
        bool rememberPosition)
    {
        _settings.Current.Player.RememberPosition = rememberPosition;
        var file = CreateFile("显式打开.mp4");

        await _viewModel.OpenStartupAsync(passFile ? [file] : []);

        Assert.Equal(0, _history.LatestUnfinishedQueryCount);
        Assert.Equal(passFile ? file : null, _player.LastRequest?.FilePath);
        Assert.Equal(passFile, _player.LastRequest?.AutoPlay == true);
    }

    [Fact]
    public async Task OpenStartup_WhenHistoryHasNoCandidate_LeavesPlayerEmpty()
    {
        await _viewModel.OpenStartupAsync([]);

        Assert.Equal(1, _history.LatestUnfinishedQueryCount);
        Assert.Equal(0, _player.OpenCount);
        Assert.Empty(_viewModel.Playlist.Items);
    }

    [Fact]
    public async Task OpenStartup_WhenUserOpensVideoDuringHistoryRead_KeepsUserSelection()
    {
        var pending = new TaskCompletionSource<ServiceResult<ResumeInfo?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _history.LatestUnfinishedHandler = () => pending.Task;
        var startup = _viewModel.OpenStartupAsync([]);
        var selected = CreateFile("手动选择.mp4");
        await _viewModel.Player.OpenAsync(selected);

        var old = CreateFile("旧记录.mp4");
        pending.SetResult(ServiceResult<ResumeInfo?>.Success(
            new ResumeInfo(old, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(75), false, DateTimeOffset.UtcNow, 1)));
        await startup;

        Assert.Equal(1, _player.OpenCount);
        Assert.Equal(selected, _player.LastRequest?.FilePath);
    }

    [Fact]
    public async Task OpenPaths_ChineseAndSpacePath_AddsVideoAndRequestsAutoPlay()
    {
        var file = CreateFile("桌面 视频.mp4");

        await _viewModel.AddPathsAndPlayFirstAsync([file]);

        Assert.Equal(file, Assert.Single(_viewModel.Playlist.Items).FilePath);
        Assert.Equal(file, _player.LastRequest?.FilePath);
        Assert.True(_player.LastRequest?.AutoPlay);
        Assert.Equal(1, _player.OpenCount);
    }

    [Fact]
    public async Task OpenPaths_MultipleArguments_SkipsInvalidFilesAndPlaysFirstValidVideo()
    {
        var first = CreateFile("视频 2.MP4");
        var second = CreateFile("视频 1.mkv");
        var text = CreateFile("说明.txt");

        await _viewModel.AddPathsAndPlayFirstAsync([
            Path.Combine(_root, "missing.mp4"), text, first, second, first]);

        Assert.Equal(new[] { first, second }, _viewModel.Playlist.Items.Select(item => item.FilePath));
        Assert.Equal(first, _player.LastRequest?.FilePath);
        Assert.True(_player.LastRequest?.AutoPlay);
        Assert.Equal(1, _player.OpenCount);
    }

    [Fact]
    public async Task OpenPaths_Folder_StillIncludesNestedVideosAndPlaysFirst()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "子目录")).FullName;
        var file = Path.Combine(nested, "嵌套视频.mp4");
        File.WriteAllBytes(file, []);

        await _viewModel.AddPathsAndPlayFirstAsync([_root]);

        Assert.Equal(file, Assert.Single(_viewModel.Playlist.Items).FilePath);
        Assert.Equal(file, _player.LastRequest?.FilePath);
        Assert.True(_player.LastRequest?.AutoPlay);
    }

    [Fact]
    public async Task OpenPaths_Folder_PlaysVideosInNaturalOrderUntilLastVideoEnds()
    {
        var third = CreateFile("10.mp4");
        var first = CreateFile("1.mp4");
        var second = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "2")).FullName, "视频.MKV");
        File.WriteAllBytes(second, []);
        CreateFile("说明.txt");
        long sessionId = 0;
        _player.OpenHandler = (request, _) => Task.FromResult(ServiceResult<MediaSessionInfo>.Success(
            new MediaSessionInfo(++sessionId, request.FilePath, request.AutoPlay, TimeSpan.Zero, DateTimeOffset.UtcNow)));

        await _viewModel.AddPathsAndPlayFirstAsync([_root]);

        var expectedOrder = new[] { first, second, third };
        Assert.Equal(expectedOrder, _viewModel.Playlist.Items.Select(item => item.FilePath));
        foreach (var path in expectedOrder)
        {
            Assert.Equal(path, _player.LastRequest?.FilePath);
            Assert.True(_player.LastRequest?.AutoPlay);
            var result = await _viewModel.Player.HandleEndReachedAsync(new EndReachedEventArgs
            {
                MediaSessionId = sessionId,
                FilePath = path,
                OccurredAtUtc = DateTimeOffset.UtcNow
            });
            Assert.True(result.IsSuccess, result.UserMessage);
        }

        Assert.Equal(expectedOrder.Length, _player.OpenCount);
        Assert.Empty(_viewModel.Player.LastError);
    }

    [Fact]
    public async Task OpenPaths_NoArguments_DoesNotStartPlaybackOrReportError()
    {
        await _viewModel.AddPathsAndPlayFirstAsync([]);

        Assert.Empty(_viewModel.Playlist.Items);
        Assert.Equal(0, _player.OpenCount);
        Assert.Empty(_viewModel.Playlist.LastError);
    }

    [Fact]
    public async Task OpenPaths_InvalidArguments_DoesNotStartPlaybackAndPreservesPlaylistError()
    {
        await _viewModel.AddPathsAndPlayFirstAsync([Path.Combine(_root, "missing.mp4")]);

        Assert.Empty(_viewModel.Playlist.Items);
        Assert.Equal(0, _player.OpenCount);
        Assert.NotEmpty(_viewModel.Playlist.LastError);
    }

    [Theory]
    [InlineData(PlaybackState.Playing, false)]
    [InlineData(PlaybackState.Paused, false)]
    [InlineData(PlaybackState.None, true)]
    [InlineData(PlaybackState.Stopped, true)]
    [InlineData(PlaybackState.Ended, true)]
    [InlineData(PlaybackState.Error, true)]
    public async Task OpenPaths_WithExistingPlaylist_PreservesDropPlaybackPolicy(
        PlaybackState state,
        bool shouldOpen)
    {
        await _viewModel.Playlist.AddPathsAsync([CreateFile("原视频.mp4")]);
        _viewModel.Player.PlaybackState = state;
        var added = CreateFile("新视频.mp4");

        await _viewModel.AddPathsAndPlayFirstAsync([added]);

        Assert.Equal(2, _viewModel.Playlist.Items.Count);
        Assert.Equal(shouldOpen ? 1 : 0, _player.OpenCount);
        if (shouldOpen)
        {
            Assert.Equal(added, _player.LastRequest?.FilePath);
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        try
        {
            await _viewModel.Player.DisposeAsync();
        }
        finally
        {
            Directory.Delete(_root, true);
        }
    }

    private string CreateFile(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, []);
        return path;
    }

    private sealed class ImmediateUiDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }
        public Task<T> InvokeAsync<T>(Func<T> action) => Task.FromResult(action());
    }
}
