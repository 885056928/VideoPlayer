using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace VideoPlayer.Services;

internal sealed record PlayerUpdate(Version Version, Uri DownloadUrl, long Size, string Sha256);

internal static class UpdateService
{
    internal const string ReleasesUrl = "https://github.com/885056928/VideoPlayer/releases";
    private const string LatestRelease = "https://api.github.com/repos/885056928/VideoPlayer/releases/latest";
    private const string AssetName = "VideoPlayer.exe";

    internal static async Task<PlayerUpdate?> CheckAsync(
        HttpClient client, Version current, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(LatestRelease, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken)
            .ConfigureAwait(false));
        var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
        {
            return null;
        }

        var tag = release.GetProperty("tag_name").GetString();
        // 发布脚本的标签是 v主版本.次版本.补丁，文件版本另有末尾的 .0。
        if (tag is null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version)
            || version.Build < 0 || version.Revision >= 0 || tag != $"v{version}" || version <= current)
        {
            return null;
        }

        const string prefix = "sha256:";
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != AssetName
                || asset.GetProperty("state").GetString() != "uploaded"
                || !asset.TryGetProperty("digest", out var digestProperty)
                || digestProperty.GetString() is not string digest || !digest.StartsWith(prefix, StringComparison.Ordinal)
                || digest.Length != prefix.Length + SHA256.HashSizeInBytes * 2
                || !digest[prefix.Length..].All(Uri.IsHexDigit)
                || !asset.GetProperty("size").TryGetInt64(out var size) || size <= 0)
            {
                continue;
            }

            // 仅从本项目的固定版本下载，避免使用返回数据中的任意地址或跳到更新的版本。
            var url = new Uri($"{ReleasesUrl}/download/{tag}/{AssetName}");
            return new PlayerUpdate(version, url, size, digest[prefix.Length..]);
        }

        return null;
    }

    internal static async Task DownloadAsync(
        HttpClient client, PlayerUpdate update, Stream output, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long received = 0;
        var percent = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            received += read;
            if (received > update.Size)
            {
                throw new InvalidDataException("下载文件超过发布大小。");
            }

            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            var next = (int)(100.0 * received / update.Size);
            if (next != percent)
            {
                percent = next;
                progress?.Report(percent);
            }
        }

        if (received != update.Size || !Convert.ToHexString(hash.GetHashAndReset())
            .Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("下载文件大小或 SHA256 校验失败。");
        }
    }
}
