using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Serilog;
using VideoPlayer.Services;

namespace VideoPlayer;

public partial class MainWindow
{
    private CancellationTokenSource? _updateCancellation;
    private Task? _updateTask;
    private UpdateInstaller? _installedUpdate;

    internal Task CheckForUpdatesAsync()
    {
        return _shutdownStarted ? Task.CompletedTask : _updateTask ??= CheckForUpdatesCoreAsync();
    }

    private async Task CheckForUpdatesCoreAsync()
    {
        using var lifetime = new CancellationTokenSource();
        _updateCancellation = lifetime;
        var accepted = false;
        try
        {
            var assembly = typeof(App).Assembly;
            var current = assembly.GetName().Version!;
            var singleFile = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Any(attribute => attribute.Key == "SingleFile" && bool.TryParse(attribute.Value, out var value) && value);
            var executable = Environment.ProcessPath!;
            await UpdateInstaller.CleanBackupAsync(executable);

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"VideoPlayer/{current.ToString(3)}");
            using var check = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            check.CancelAfter(TimeSpan.FromSeconds(10));
            var update = await UpdateService.CheckAsync(client, current, check.Token);
            if (update is null || _shutdownStarted)
            {
                return;
            }

            var action = singleFile
                ? $"是否下载并更新？下载完成后将保存播放进度并重启播放器。\n下载大小约 {update.Size / 1048576.0:F1} MB。"
                : "当前为开发版，是否打开 GitHub 发布页下载新版？";
            var answer = MessageBox.Show(this,
                $"发现新版本 v{update.Version}，当前版本为 v{current.ToString(3)}。\n\n{action}",
                "VideoPlayer 更新", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes || _shutdownStarted)
            {
                return;
            }

            accepted = true;
            // 仅单文件发布版能独立替换自身，开发环境需保留原有启动程序和依赖。
            if (!singleFile)
            {
                using var browser = Process.Start(new ProcessStartInfo($"{UpdateService.ReleasesUrl}/tag/v{update.Version}")
                {
                    UseShellExecute = true
                });
                return;
            }

            using var download = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            download.CancelAfter(TimeSpan.FromMinutes(15));
            var progress = new Progress<int>(percent =>
            {
                if (_updateCancellation is not null && !_shutdownStarted)
                {
                    ShowUpdateProgress(percent);
                }
            });
            ShowUpdateProgress(0);
            _installedUpdate = await UpdateInstaller.InstallAsync(client, update, executable, progress, download.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // 主窗口正在关闭，取消检查或下载，无需弹出错误。
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Player update failed. User accepted: {Accepted}", accepted);
            if (accepted && !_shutdownStarted)
            {
                MessageBox.Show(this,
                    "更新未完成。请检查网络和程序目录的写入权限，或在 GitHub Releases 手动下载新版。",
                    "VideoPlayer 更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            _updateCancellation = null;
            if (accepted && !_shutdownStarted)
            {
                HeaderMediaTitleText.GetBindingExpression(TextBlock.TextProperty)?.UpdateTarget();
            }
        }

        if (_installedUpdate is not null && !_shutdownStarted)
        {
            Close();
        }
    }

    private void ShowUpdateProgress(int percent)
    {
        HeaderMediaTitleText.SetCurrentValue(TextBlock.TextProperty, $"正在下载更新 {percent}%");
    }

    private void RestartAfterUpdate()
    {
        if (_installedUpdate is null)
        {
            return;
        }

        try
        {
            _installedUpdate.Restart();
        }
        catch (Exception exception)
        {
            MessageBox.Show($"自动重启失败，请手动打开播放器。\n{exception.Message}",
                "VideoPlayer 更新", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
