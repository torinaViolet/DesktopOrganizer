using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DesktopOrganizer.Core;
using DesktopOrganizer.Ui;

namespace DesktopOrganizer.Tests;

internal static partial class Program
{
    private static int WindowProbe()
    {
        var app = new Application();
        var window = new Window { Title = "DesktopOrganizer process probe", Width = 50, Height = 50,
            ShowActivated = false, Opacity = 0, Left = -28000, Top = -28000 };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
        timer.Tick += (_, _) => app.Shutdown(3);
        timer.Start();
        return app.Run(window);
    }

    private static void ProcessChecks(DockController controller)
    {
        var host = Path.Combine(AppContext.BaseDirectory, "DesktopOrganizer.Tests.exe");
        foreach (var force in new[] { false, true })
        {
            using var child = Process.Start(new ProcessStartInfo(host, "--window-probe")
                { UseShellExecute = false, CreateNoWindow = true })!;
            RunningProgram? match = null;
            Check(SpinWait.SpinUntil(() => (match = RunningProgram.Find([host]).SingleOrDefault(p => p.Id == child.Id)) != null,
                TimeSpan.FromSeconds(10)), "match the disposable window by exact executable and PID");
            var card = new AppCard(new CatalogApp("probe", "测试进程", host, host, null,
                new(host, "", AppContext.BaseDirectory), false, null, null), "测试进程", false, false, 0);
            var menu = new ContextMenu();
            controller.FillMenu(menu, card);
            controller.AddRunningActions(menu, card, () => { });
            bool Has(string label) => menu.Items.OfType<MenuItem>().Any(i => i.Header is TextBlock t && t.Text == label);
            PumpUntil(() => Has("结束进程…"), 3000);
            Check(Has("关闭窗口") && Has("结束进程…"), "Dock menu offers normal and confirmed force-close actions");
            bool rejected = false;
            try { (match! with { Started = 0 }).Close(force); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && !child.HasExited, "reject stale process identity without closing the window");
            match!.Close(force);
            Check(child.WaitForExit(5000) && (force || child.ExitCode == 0),
                force ? "end only the selected test process" : "ask the selected test window to close gracefully");
        }
    }

    private static async Task CheckPublicRelease(string root, string digest)
    {
        var updates = new GitHubUpdates(current: new Version(2, 6, 2));
        var release = await updates.CheckAsync();
        Check(release != null && release.Version == GitHubUpdates.Current &&
            digest.Equals(release.Digest, StringComparison.OrdinalIgnoreCase), "GitHub latest points at the expected build");
        var installer = await updates.DownloadAsync(release!, root, null, default);
        Check(File.Exists(installer.Path) && new FileInfo(installer.Path).Length == release!.Bytes,
            "public installer verified against GitHub and its checksum file without executing it");
        Check(await new GitHubUpdates().CheckAsync() == null, "the installed release never offers itself as an update");
    }

    // Opt-in only. Never use the real desktop, change Explorer preferences or empty the Recycle Bin.
    private static void ShellChecks(bool recycle)
    {
        Console.WriteLine($"Desktop flag read succeeded. Hidden={DesktopIcons.Access(null)}");
        if (!recycle) return;
        var root = Directory.CreateTempSubdirectory("DesktopOrganizer-check-").FullName;
        var sample = Path.Combine(root, $"Dock-Recycle-Probe-{Guid.NewGuid():N}.txt");
        File.WriteAllText(sample, "Temporary DesktopOrganizer recycle test");
        Console.WriteLine(sample);
        var inspected = RecycleItem.Inspect(sample, Path.Combine(root, "settings"), []);
        RecycleBin.Move(inspected, Path.Combine(root, "settings"), []);
        Check(!File.Exists(sample), "test file moved by Windows into the Recycle Bin");
    }
}
