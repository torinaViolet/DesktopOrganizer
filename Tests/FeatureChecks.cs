using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Tests;

internal static partial class Program
{
    private static void FeatureChecks(string root)
    {
        var hidden = false;
        int writes = 0;
        var desktop = new DesktopIcons(() => hidden, hide => { hidden = hide; writes++; });
        desktop.Apply(true);
        desktop.Apply(true);
        Check(hidden && writes == 1, "applying desktop hide twice never toggles it back");
        desktop.Apply(false);
        Check(!hidden && writes == 2, "restore icons hidden by the app");
        hidden = true;
        desktop.Apply(true);
        desktop.Apply(false);
        Check(hidden && writes == 2, "leave a pre-hidden Windows desktop untouched");
        var store = new DockStore(Path.Combine(root, "feature-options"));
        var state = store.Load().State;
        Check(state.Settings is { HideDesktopIcons: false, CheckForUpdates: true }, "safe defaults for old profiles");
        store.Save(state with { Settings = state.Settings with { HideDesktopIcons = true, CheckForUpdates = false } });
        Check(store.Load().State.Settings is { HideDesktopIcons: true, CheckForUpdates: false },
            "desktop and update preferences survive a restart");

        var guard = new RecycleGuard();
        Check(guard.PreDeleteItem(0x80, 0) == 0 && guard.PreDeleteItem(0, 0) < 0 && guard.Refused &&
            guard.PreDeleteItem(0x80, 0) < 0, "veto permanent deletion and all shell retries");
        guard = new RecycleGuard();
        guard.PostDeleteItem(0x80, 0, 0, 0);
        Check(!guard.Recycled, "a missing Recycle Bin object cannot count as success");
        var process = new RunningProgram(1111, 0, Path.Combine(Environment.SystemDirectory, "explorer.exe"), "");
        Check(!process.CanClose && !(process with { Path = Environment.ProcessPath!, Id = Environment.ProcessId }).CanClose,
            "never offer to terminate the Windows shell or the Dock itself");
        Task.Run(() => UpdateChecks(root)).GetAwaiter().GetResult();
    }

    private sealed class ReleaseServer(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.RequestUri is not { Scheme: "https", Host: "api.github.com" } uri ||
                !uri.AbsolutePath.StartsWith("/repos/torinaViolet/DesktopOrganizer/releases/", StringComparison.Ordinal) ||
                request.Headers.Authorization != null || request.Method != HttpMethod.Get)
                throw new InvalidOperationException("unexpected update request");
            return Task.FromResult(respond(uri));
        }
    }

    private static async Task UpdateChecks(string root)
    {
        var bytes = "test installer"u8.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var current = new Version(2, 7, 0);
        const string name = "DesktopOrganizer-2.10.0-Setup-x64.exe";
        byte[] Metadata(string tag = "v2.10.0", bool draft = false, bool preview = false, string file = name) =>
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                tag_name = tag, draft, prerelease = preview,
                assets = new[]
                {
                    new { id = 12, name = file, size = bytes.Length, state = "uploaded", digest = "sha256:" + digest.ToLowerInvariant() },
                    new { id = 13, name = file + ".sha256", size = 100, state = "uploaded", digest = "" }
                }
            });
        Check(GitHubUpdates.Parse(Metadata("v2.7.0"), current) == null &&
            GitHubUpdates.Parse(Metadata("v2.6.2"), current) == null &&
            GitHubUpdates.Parse(Metadata(preview: true), current) == null &&
            GitHubUpdates.Parse(Metadata(draft: true), current) == null,
            "skip equal, older, draft and preview versions");
        static bool Invalid(Action run)
        {
            try { run(); return false; }
            catch (InvalidDataException) { return true; }
        }
        Check(Invalid(() => GitHubUpdates.Parse(Metadata("v2.10.0-rc1"), current)) &&
            Invalid(() => GitHubUpdates.Parse(Metadata(file: "different.exe"), current)),
            "require canonical tags and expected release assets");
        var data = Path.Combine(root, "update-download");
        string mode = "valid";
        using var client = new HttpClient(new ReleaseServer(uri => uri.Segments.Last() switch
        {
            "latest" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Metadata()) },
            "13" => new(HttpStatusCode.OK) { Content = new StringContent(mode == "badChecksum" ? "bad" : $"{digest}  {name}\r\n") },
            "12" when mode == "redirect" => new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://example.org/download") } },
            "12" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(mode switch
                { "damaged" => new byte[bytes.Length], "truncated" => bytes[..^1], _ => bytes }) },
            _ => throw new InvalidOperationException()
        }));
        var updates = new GitHubUpdates(client, current);
        var release = (await updates.CheckAsync())!;
        Check(release.Version == new Version(2, 10, 0) && release.FileName == name,
            "compare versions numerically and use the expected x64 installer");
        var installer = await updates.DownloadAsync(release, data, null, default);
        Check(File.ReadAllBytes(installer.Path).SequenceEqual(bytes), "accept only the matching two-source SHA-256 and exact length");
        foreach (var failure in new[] { "badChecksum", "damaged", "truncated", "redirect", "cancel" })
        {
            mode = failure;
            bool failed = false;
            try { await updates.DownloadAsync(release, data, null, new CancellationToken(mode == "cancel")); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException) { failed = true; }
            Check(failed && !Directory.EnumerateFiles(data, "*.part").Any() && File.ReadAllBytes(installer.Path).SequenceEqual(bytes),
                $"update {failure} cannot replace the verified installer or leave a partial file");
        }
        File.WriteAllBytes(installer.Path, new byte[bytes.Length]);
        Check(Invalid(installer.Start), "recheck changed download before launching any installer");
    }
}
