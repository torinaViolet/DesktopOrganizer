using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopOrganizer.Core;

internal sealed record UpdateRelease(Version Version, long InstallerId, long ChecksumId, long Bytes, string Digest)
{
    internal string FileName => GitHubUpdates.InstallerName(Version);
    internal string Page => $"{GitHubUpdates.Releases}/tag/v{Version}";
}

internal sealed record VerifiedInstaller(UpdateRelease Release, string Path)
{
    internal void Start()
    {
        // Recheck while holding a read-only handle that prevents replacement up to process creation.
        using var file = File.OpenRead(Path);
        if (file.Length != Release.Bytes ||
            !Convert.ToHexString(SHA256.HashData(file)).Equals(Release.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包已变化，请重新下载。");
        using var process = Process.Start(new ProcessStartInfo(Path)
        {
            UseShellExecute = true, WorkingDirectory = System.IO.Path.GetDirectoryName(Path)!
        }) ?? throw new IOException("安装程序未启动。");
    }
}

internal sealed class GitHubUpdates(HttpClient? client = null, Version? current = null)
{
    private const string Repository = "torinaViolet/DesktopOrganizer";
    internal const string Releases = "https://github.com/" + Repository + "/releases";
    private const string Api = "https://api.github.com/repos/" + Repository + "/releases/";
    private const long Limit = 256L * 1024 * 1024;
    internal static readonly Version Current = Version.Parse(typeof(GitHubUpdates).Assembly.GetName().Version!.ToString(3));
    private static readonly HttpClient Shared = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _client = client ?? Shared;
    internal UpdateRelease? Available { get; private set; }

    internal static string InstallerName(Version version) => $"DesktopOrganizer-{version}-Setup-x64.exe";

    internal static bool IsExpectedError(Exception ex) => ex is IOException or InvalidDataException
        or HttpRequestException or OperationCanceledException or JsonException or UnauthorizedAccessException
        or CryptographicException;

    private sealed record Asset(long id, string name, string state, long size, string? digest);
    private sealed record Release(string tag_name, bool draft, bool prerelease, Asset[] assets);

    internal static UpdateRelease? Parse(byte[] data, Version current)
    {
        var release = JsonSerializer.Deserialize<Release>(data);
        if (release == null || release.draft || release.prerelease) return null;
        var tag = release.tag_name;
        if (string.IsNullOrEmpty(tag) || tag[0] != 'v' || !Version.TryParse(tag[1..], out var version)
            || version.Build < 0 || version.Revision >= 0 || tag != $"v{version}")
            throw new InvalidDataException("GitHub 发布版本号格式无效。");
        if (version <= current) return null;
        var name = InstallerName(version);
        Asset Get(string file)
        {
            var matches = release.assets?.Where(a => a != null && a.name == file && a.state == "uploaded" && a.id > 0).ToArray();
            if (matches is not [var asset]) throw new InvalidDataException($"发布页缺少唯一可用的 {file}。");
            return asset;
        }
        var exe = Get(name);
        var checksum = Get(name + ".sha256");
        if (exe.size is <= 0 or > Limit || checksum.size is <= 0 or > 1024 || exe.id == checksum.id
            || exe.digest is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal)
            || !digest[7..].All(Uri.IsHexDigit))
            throw new InvalidDataException("发布附件的大小或 SHA-256 摘要无效。");
        return new(version, exe.id, checksum.id, exe.size, digest[7..]);
    }

    internal async Task<UpdateRelease?> CheckAsync(CancellationToken cancellation = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await GetAsync("latest", false, timeout.Token);
        var data = await ReadSmallAsync(response, 1024 * 1024, timeout.Token);
        return Available = Parse(data, current ?? Current);
    }

    private async Task<HttpResponseMessage> GetAsync(string path, bool asset, CancellationToken token)
    {
        // Never follow a URL supplied in release notes or asset names.
        var url = new Uri(Api + path);
        for (var hop = 0; hop < 4; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"DesktopOrganizer/{Current}");
            request.Headers.Accept.ParseAdd(asset ? "application/octet-stream" : "application/vnd.github+json");
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if (asset && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308
                    && response.Headers.Location is { IsAbsoluteUri: true } next
                    && next.Scheme == Uri.UriSchemeHttps && next.IsDefaultPort && next.UserInfo.Length == 0
                    && next.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com")
                {
                    url = next;
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new IOException(asset ? "发布附件已移除，请重新检查更新。" : "GitHub 暂无可用的正式版本。");
                throw new IOException($"GitHub 请求失败（HTTP {(int)response.StatusCode}），请稍后重试。");
            }
        }
        throw new IOException("下载重定向次数过多。");
    }

    private static async Task<byte[]> ReadSmallAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("GitHub 返回内容过大。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    internal async Task<VerifiedInstaller> DownloadAsync(UpdateRelease release, string directory,
        IProgress<int>? progress, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(12));
        var token = timeout.Token;
        using var checksum = await GetAsync($"assets/{release.ChecksumId}", true, token).ConfigureAwait(false);
        var text = System.Text.Encoding.UTF8.GetString(await ReadSmallAsync(checksum, 1024, token).ConfigureAwait(false))
            .TrimStart('\uFEFF').TrimEnd();
        if (!string.Equals(text, $"{release.Digest}  {release.FileName}", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("校验文件与 GitHub 的附件摘要不一致，已停止下载。");
        using var response = await GetAsync($"assets/{release.InstallerId}", true, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != release.Bytes)
            throw new InvalidDataException("安装包大小与发布记录不一致。");
        Directory.CreateDirectory(directory);
        var final = Path.Combine(directory, release.FileName);
        var part = Path.Combine(directory, $"{Guid.NewGuid():N}.part");
        try
        {
            using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long total = 0;
                int count, last = -1;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    total += count;
                    if (total > release.Bytes) throw new InvalidDataException("下载内容超出预期。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    var percent = (int)(total * 100 / release.Bytes);
                    if (percent != last) progress?.Report(last = percent);
                }
                if (total != release.Bytes ||
                    !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(release.Digest)))
                    throw new InvalidDataException("安装包校验失败，已停止安装。");
            }
            token.ThrowIfCancellationRequested();
            File.Move(part, final, overwrite: true);
            return new(release, final);
        }
        finally
        {
            try { File.Delete(part); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
