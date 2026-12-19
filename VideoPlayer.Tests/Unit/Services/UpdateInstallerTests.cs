using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using VideoPlayer.Services;
using Xunit;

namespace VideoPlayer.Tests.Unit.Services;

public sealed class UpdateInstallerTests : IDisposable
{
    public UpdateInstallerTests()
    {
        _directory = Directory.CreateTempSubdirectory("播放器 更新 ");
        _executable = Path.Combine(_directory.FullName, "我的播放器.exe");
        File.WriteAllText(_executable, "old player");
    }

    private readonly DirectoryInfo _directory;
    private readonly string _executable;

    [Fact]
    public async Task InstallAsync_LeavesOldPlayerIntactOnBadDownload()
    {
        using var client = new HttpClient(new PackageHandler([1, 2, 3]));
        var release = CreateRelease([1, 2, 4], new Version(1, 0, 1));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateInstaller.InstallAsync(client, release, _executable, null, CancellationToken.None));

        Assert.Equal("old player", File.ReadAllText(_executable));
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task InstallAsync_CancelDuringDownloadRemovesPartialFile()
    {
        var bytes = new byte[256 * 1024];
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new PackageHandler(bytes));
        var release = CreateRelease(bytes, new Version(1, 0, 1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UpdateInstaller.InstallAsync(client, release, _executable, new CancelOnProgress(cancellation), cancellation.Token));

        Assert.Equal("old player", File.ReadAllText(_executable));
        Assert.Single(_directory.GetFiles());
    }

    private sealed class CancelOnProgress(CancellationTokenSource cancellation) : IProgress<int>
    {
        public void Report(int value) => cancellation.Cancel();
    }

    [Fact]
    public async Task InstallAsync_RejectsMislabeledVersion()
    {
        var bytes = File.ReadAllBytes(typeof(App).Assembly.Location);
        using var client = new HttpClient(new PackageHandler(bytes));
        var release = CreateRelease(bytes, new Version(99, 0, 0));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateInstaller.InstallAsync(client, release, _executable, null, CancellationToken.None));

        Assert.Equal("old player", File.ReadAllText(_executable));
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task InstallAsync_UsesOriginalPathAndRestoresOldPlayerIfStartFails()
    {
        var assembly = typeof(App).Assembly;
        var bytes = File.ReadAllBytes(assembly.Location);
        using var client = new HttpClient(new PackageHandler(bytes));
        var version = Version.Parse(assembly.GetName().Version!.ToString(3));

        var installed = await UpdateInstaller.InstallAsync(
            client, CreateRelease(bytes, version), _executable, null, CancellationToken.None);

        Assert.Equal(bytes, File.ReadAllBytes(_executable));
        Assert.Equal(2, _directory.GetFiles().Length);
        // 模拟新版文件被隔离，验证无法启动时会恢复之前的文件。
        File.Delete(_executable);
        Assert.Throws<System.ComponentModel.Win32Exception>(() => installed.Restart());
        Assert.Equal("old player", File.ReadAllText(_executable));
        Assert.Single(_directory.GetFiles());
    }

    public void Dispose() => _directory.Delete(true);

    private static PlayerUpdate CreateRelease(byte[] bytes, Version version)
        => new(version, new Uri("https://example.invalid/VideoPlayer.exe"), bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)));

    private sealed class PackageHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }
}
