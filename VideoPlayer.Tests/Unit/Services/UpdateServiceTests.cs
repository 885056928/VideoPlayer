using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using VideoPlayer.Services;
using Xunit;

namespace VideoPlayer.Tests.Unit.Services;

public sealed class UpdateServiceTests
{
    private static readonly byte[] Package = "new release"u8.ToArray();
    private static readonly string Hash = Convert.ToHexStringLower(SHA256.HashData(Package));

    [Theory]
    [InlineData("v1.0.10", true)]
    [InlineData("v1.1.0", true)]
    [InlineData("v1.0.9", false)]
    [InlineData("v1.0.8", false)]
    [InlineData("v1.0.10-beta", false)]
    [InlineData("v1.0.10.1", false)]
    [InlineData("invalid", false)]
    public async Task CheckAsync_OnlyOffersNewerStableVersions(string tag, bool expected)
    {
        using var client = CreateClient(tag);
        var update = await UpdateService.CheckAsync(client, new Version(1, 0, 9, 0), CancellationToken.None);

        Assert.Equal(expected, update is not null);
    }

    [Theory]
    [InlineData(true, false, "VideoPlayer.exe", "uploaded", true)]
    [InlineData(false, true, "VideoPlayer.exe", "uploaded", true)]
    [InlineData(false, false, "other.exe", "uploaded", true)]
    [InlineData(false, false, "VideoPlayer.exe", "new", true)]
    [InlineData(false, false, "VideoPlayer.exe", "uploaded", false)]
    public async Task CheckAsync_SkipsUnusableReleases(
        bool draft, bool prerelease, string name, string state, bool validDigest)
    {
        using var client = CreateClient("v1.1.0", draft, prerelease, name, state, validDigest);
        Assert.Null(await UpdateService.CheckAsync(client, new Version(1, 0, 0), CancellationToken.None));
    }

    [Fact]
    public async Task DownloadAsync_UsesFixedRepositoryAndVerifiesPackage()
    {
        using var client = CreateClient("v1.0.10");
        var update = await UpdateService.CheckAsync(client, new Version(1, 0, 9), CancellationToken.None);
        using var output = new MemoryStream();

        await UpdateService.DownloadAsync(client, Assert.IsType<PlayerUpdate>(update), output, null, CancellationToken.None);

        Assert.Equal(Package, output.ToArray());
    }

    [Theory]
    [InlineData("short")]
    [InlineData("longer than release")]
    [InlineData("bad release")]
    public async Task DownloadAsync_RejectsWrongLengthOrDigest(string data)
    {
        using var client = CreateClient("v1.0.10", download: System.Text.Encoding.UTF8.GetBytes(data));
        var update = await UpdateService.CheckAsync(client, new Version(1, 0, 9), CancellationToken.None);
        using var output = new MemoryStream();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateService.DownloadAsync(client, update!, output, null, CancellationToken.None));
    }

    [Fact]
    public async Task DownloadAsync_CanCancelBeforeWriting()
    {
        using var client = CreateClient("v1.0.10");
        var update = await UpdateService.CheckAsync(client, new Version(1, 0, 9), CancellationToken.None);
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UpdateService.DownloadAsync(client, update!, output, null, new CancellationToken(true)));
        Assert.Empty(output.ToArray());
    }

    private static HttpClient CreateClient(
        string tag, bool draft = false, bool prerelease = false, string name = "VideoPlayer.exe",
        string state = "uploaded", bool validDigest = true, byte[]? download = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            tag_name = tag, draft, prerelease,
            assets = new[]
            {
                new
                {
                    name, state, size = Package.Length,
                    digest = validDigest ? "sha256:" + Hash : null,
                    browser_download_url = "https://example.invalid/untrusted.exe"
                }
            }
        });
        return new HttpClient(new ReleaseHandler(json, download ?? Package));
    }

    private sealed class ReleaseHandler(string json, byte[] download) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri?.AbsoluteUri switch
                {
                    "https://api.github.com/repos/885056928/VideoPlayer/releases/latest" => new StringContent(json),
                    "https://github.com/885056928/VideoPlayer/releases/download/v1.0.10/VideoPlayer.exe" =>
                        new ByteArrayContent(download),
                    _ => throw new InvalidOperationException("Unexpected request " + request.RequestUri)
                }
            };
            return Task.FromResult(response);
        }
    }
}
