using System.Diagnostics;
using System.IO;
using System.Net.Http;
using Serilog;

namespace VideoPlayer.Services;

internal sealed class UpdateInstaller
{
    private UpdateInstaller(string executable)
    {
        _executable = executable;
        _id = Guid.NewGuid();
    }

    private const string PreviousPlayer = "VIDEOPLAYER_UPDATE_PARENT";
    private readonly string _executable;
    private readonly Guid _id;
    private string Backup => $"{_executable}.{_id:N}.bak";

    internal static async Task<UpdateInstaller> InstallAsync(
        HttpClient client, PlayerUpdate update, string executable, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var installer = new UpdateInstaller(executable);
        var pending = $"{executable}.{installer._id:N}.tmp";
        var originalWriteTime = File.GetLastWriteTimeUtc(executable);
        // 临时文件放在同一目录，确保下载失败时不改动正在运行的程序，替换也不跨卷。
        var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 81920, FileOptions.Asynchronous);
        try
        {
            await using (output)
            {
                await UpdateService.DownloadAsync(client, update, output, progress, cancellationToken);
            }

            var info = FileVersionInfo.GetVersionInfo(pending);
            if (info.ProductName != "VideoPlayer" || info.FileVersion != $"{update.Version}.0")
            {
                throw new InvalidDataException("程序版本与发布标签不一致。");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (File.GetLastWriteTimeUtc(executable) != originalWriteTime)
            {
                throw new IOException("下载期间播放器已被其他进程替换。");
            }

            File.Replace(pending, executable, installer.Backup);
            return installer;
        }
        catch
        {
            File.Delete(pending);
            throw;
        }
    }

    internal void Restart()
    {
        var start = new ProcessStartInfo(_executable) { UseShellExecute = false };
        start.Environment[PreviousPlayer] = $"{Environment.ProcessId}:{_id:N}";
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("新版播放器未启动。");
        }
        catch
        {
            File.Move(Backup, _executable, overwrite: true);
            throw;
        }
    }

    internal static async Task CleanBackupAsync(string executable)
    {
        var previous = Environment.GetEnvironmentVariable(PreviousPlayer);
        if (previous is null)
        {
            return;
        }

        Environment.SetEnvironmentVariable(PreviousPlayer, null);
        var parts = previous.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var pid) || !Guid.TryParseExact(parts[1], "N", out var id))
        {
            return;
        }

        // 旧进程退出后 Windows 才能删除其映像。只按本次更新标识构造同目录备份名。
        try
        {
            try
            {
                using var parent = Process.GetProcessById(pid);
                await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (ArgumentException)
            {
                // 新版启动时原进程通常已经退出。
            }

            File.Delete($"{executable}.{id:N}.bak");
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Could not remove the previous player backup.");
        }
    }
}
