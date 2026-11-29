using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using VideoPlayer.Enums;
using VideoPlayer.Helpers;
using VideoPlayer.Interfaces;
using VideoPlayer.Models;
using VideoPlayer.Services;

namespace VideoPlayer.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(
        PlayerViewModel player,
        PlaylistViewModel playlist,
        VideoInfoViewModel videoInfo,
        ISettingsService settings)
    {
        Player = player;
        Playlist = playlist;
        VideoInfo = videoInfo;
        Settings = settings;
        Player.MediaParsed += OnMediaParsed;
    }

    #region 属性
    private bool _playlistLoaded;

    public PlayerViewModel Player { get; }

    public PlaylistViewModel Playlist { get; }

    public VideoInfoViewModel VideoInfo { get; }

    public ISettingsService Settings { get; }
    #endregion

    #region 命令
    #endregion

    #region 方法
    internal Task RecyclePlaylistItemsAsync(IReadOnlyList<PlaylistItem> items)
        => Playlist.RemoveItemsAsync(items, path => Player.RecycleMediaAsync(path, FileService.RecycleVideo));

    internal async Task RestorePlaylistAsync()
    {
        var paths = Settings.Current.PlaylistSession?.Paths?.Where(File.Exists).ToArray();
        if (paths is { Length: > 0 })
        {
            await Playlist.AddPathsAsync(paths);
        }

        _playlistLoaded = true;
    }

    internal async Task OpenStartupAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0)
        {
            await Playlist.AddPathsAsync(paths, recursive: true);
            var explicitFile = FindStartupFile(paths);
            if (explicitFile is not null)
            {
                await Player.OpenAsync(explicitFile);
            }

            return;
        }

        var saved = Settings.Current.PlaylistSession;
        if (saved is null)
        {
            // 旧版配置没有保存列表时，仍可从播放历史恢复一个视频。
            await Player.RestoreLastUnfinishedAsync();
            if (Player.RestorableMediaPath is not null)
            {
                Playlist.SelectCurrent();
            }
        }
        else if (Settings.Current.Player.RememberPosition && saved.MediaPath is { } path
            && Playlist.GetPathSnapshot().Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            var opened = await Player.RestoreSavedMediaAsync(path, TimeSpan.FromTicks(Math.Max(0, saved.PositionTicks)));
            if (opened.IsSuccess)
            {
                Playlist.SelectCurrent();
            }
        }
    }

    private string? FindStartupFile(IReadOnlyList<string> paths)
    {
        var queue = new HashSet<string>(Playlist.GetPathSnapshot(), StringComparer.OrdinalIgnoreCase);
        // 逐个处理启动参数，保留文件夹与文件的传入顺序，也允许打开列表中已存在的文件。
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                var filePath = Path.GetFullPath(path);
                if (queue.Contains(filePath))
                {
                    return filePath;
                }
            }

            if (Directory.Exists(path))
            {
                var folder = Path.GetFullPath(path);
                var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
                var first = queue.Where(file => file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(file => file, Comparer<string>.Create(PathHelper.NaturalCompare))
                    .FirstOrDefault();
                if (first is not null)
                {
                    return first;
                }
            }
        }

        return null;
    }

    internal Task<ServiceResult> SavePlaylistSessionAsync(CancellationToken cancellationToken = default)
    {
        if (!_playlistLoaded)
        {
            return Task.FromResult(ServiceResult.Success());
        }

        var paths = Playlist.GetPathSnapshot();
        var rememberPosition = Settings.Current.Player.RememberPosition;
        var activePath = Player.RestorableMediaPath;
        var positionTicks = Player.Position.Ticks;
        if (activePath is null && Player.PlaybackState is PlaybackState.None or PlaybackState.Opening
            && Settings.Current.PlaylistSession is { } previous)
        {
            // 启动恢复还没打开媒体时关闭窗口，应保留已保存的位置。
            activePath = previous.MediaPath;
            positionTicks = previous.PositionTicks;
        }

        // 当前播放的文件若已从列表移除，不应在下次启动时自动重新加入。
        var canRestoreMedia = rememberPosition && paths.Contains(activePath, StringComparer.OrdinalIgnoreCase);
        Settings.Current.PlaylistSession = new PlaylistSessionSettings
        {
            Paths = paths,
            MediaPath = canRestoreMedia ? activePath : null,
            PositionTicks = canRestoreMedia ? Math.Max(0, positionTicks) : 0
        };
        return Settings.SaveAsync(cancellationToken);
    }

    internal async Task AddPathsAndPlayFirstAsync(IReadOnlyList<string> paths)
    {
        // 空路径列表没有可导入的内容，不触发“没有找到视频”的列表错误。
        if (paths.Count == 0)
        {
            return;
        }

        // 启动参数和拖放共用添加、筛选与播放策略，完整保留带空格的文件路径。
        var wasEmpty = Playlist.Items.Count == 0;
        var result = await Playlist.AddPathsAsync(paths, recursive: true);
        if (!result.IsSuccess || result.Value is not { Count: > 0 } added)
        {
            return;
        }

        var state = Player.PlaybackState;
        if (wasEmpty
            || state is PlaybackState.None
                or PlaybackState.Stopped
                or PlaybackState.Ended
                or PlaybackState.Error)
        {
            await Player.OpenAsync(added[0].FilePath);
        }
    }

    private async void OnMediaParsed(object? sender, Models.Events.MediaParsedEventArgs e)
    {
        try
        {
            await VideoInfo.RefreshAsync(Player.Snapshot, Player.Tracks);
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "Failed to refresh media information.");
        }
    }
    #endregion
}
