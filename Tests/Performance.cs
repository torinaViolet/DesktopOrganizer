using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopOrganizer.Core;
using DesktopOrganizer.Ui;

namespace DesktopOrganizer.Tests;

internal static partial class Program
{
    // Separate processes share only this disposable catalog, never the regular profile.
    private static int CatalogPerformance(string path, bool cold)
    {
        var store = new DockStore(path);
        var clock = Stopwatch.StartNew();
        var read = AppCatalog.BeginInitialRead(store, [], force: cold);
        var preview = read.Preview.GetAwaiter().GetResult();
        var first = clock.Elapsed.TotalMilliseconds;
        var scan = read.Complete.GetAwaiter().GetResult();
        var elapsed = clock.Elapsed.TotalMilliseconds;
        Console.WriteLine($"cache={scan.Cache.Preview} previewMs={first:F1} previewCount={preview.Length} completeMs={elapsed:F1} count={scan.Apps.Length} " +
            $"same={scan.Apps.SequenceEqual(preview)} links={scan.Cache.Links} packages={scan.Cache.Packages} matches={scan.Cache.Matches} written={scan.Cache.Written}");
        return 0;
    }

    // Run in its own process, using an isolated profile. Report timings, don't gate correctness on hardware speed.
    private static int Performance(string root, bool? cold = null)
    {
        var store = new DockStore(root);
        var state = DockState.Empty() with
        {
            Initialized = true,
            Settings = new() { Hotkey = "", PanelFullscreen = false, PinPanelOpen = true, RunningDots = false }
        };
        store.Save(state);
        var clock = Stopwatch.StartNew();
        double Now() => clock.Elapsed.TotalMilliseconds;
        var initial = cold.HasValue ? AppCatalog.BeginInitialRead(store, [], force: cold.Value) : null;
        using var controller = new DockController(store, state, null);
        var panel = controller.Panel;
        panel.ShowActivated = panel.IsHitTestVisible = panel.Topmost = false;
        panel.Opacity = 0;
        panel.Left = 100;
        panel.Top = 50;
        panel.Width = 920;
        panel.Height = 620;
        var constructed = Now();
        var first = 0d;
        var firstLayout = 0d;
        var firstFrame = 0d;
        EventManager.RegisterClassHandler(typeof(LauncherTile), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (firstLayout == 0 && sender is LauncherTile { DataContext: LauncherItem }) firstLayout = Now();
            }));
        void FirstFrame(object? sender, EventArgs e)
        {
            if (firstLayout == 0) return;
            firstFrame = Now();
            CompositionTarget.Rendering -= FirstFrame;
        }
        CompositionTarget.Rendering += FirstFrame;
        var changed = 0;
        var populated = new System.Collections.Generic.List<(double Time, int Count)>();
        controller.Changed += (_, _) =>
        {
            changed++;
            if (initial != null)
            {
                var count = controller.Cards(LauncherScope.All, null, "").Length;
                if (count > 0) populated.Add((Now(), count));
            }
            if (first == 0 && (panel.AppRows.Items.Count != 0 || populated.Count != 0)) first = Now();
        };
        var scan = controller.RefreshAsync(initial: initial);
        panel.PrepareToShow(false);
        panel.Show();
        var shown = Now();
        WaitFor(() => scan.IsCompleted, 30000);
        scan.GetAwaiter().GetResult();
        Pump();
        var settled = Now();
        CompositionTarget.Rendering -= FirstFrame;
        var total = controller.Cards(LauncherScope.All, null, "").Length;
        Console.WriteLine($"version={typeof(MainWindow).Assembly.GetName().Version} screen={SystemParameters.PrimaryScreenWidth:F0}x{SystemParameters.PrimaryScreenHeight:F0} tier={RenderCapability.Tier >> 16}");
        Console.WriteLine($"startup constructor={constructed:F1} show={shown:F1} firstCards={first:F1} complete={settled:F1} firstLayout={firstLayout:F1} firstRender={firstFrame:F1} entries={total} updates={changed}");
        if (initial != null)
        {
            var final = initial.Complete.GetAwaiter().GetResult();
            var same = final.Apps.SequenceEqual(initial.Preview.GetAwaiter().GetResult());
            var available = same ? populated.First() : populated.Last();
            if (available.Count != final.Apps.Length || final.Cache.Preview && !same || total == 0)
                throw new InvalidOperationException("Application set changed during the startup benchmark.");
            Console.WriteLine($"cache={final.Cache.Preview} libraryMs={Math.Max(available.Time, shown):F1} firstCount={populated[0].Count} " +
                $"links={final.Cache.Links} packages={final.Cache.Packages} matches={final.Cache.Matches} written={final.Cache.Written}");
            panel.Hide();
            return 0;
        }
        WaitFor(() => Now() > settled + 300, 1500);

        // Same catalog size and data on every run. Reuse a real system icon to isolate layout from Shell I/O.
        var path = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        var sample = Enumerable.Range(0, 600).Select(n =>
            new CatalogApp($"perf{n}", $"测试应用 {n:000}", path, null, null, null, true, null, null)).ToArray();
        typeof(DockController).GetField("_catalog", PrivateInstance)!.SetValue(controller, sample);
        Invoke(controller, "InvalidateViews");
        panel.PrepareToShow(false);
        Pump();
        var ready = Now();
        WaitFor(() => Now() > ready + 180, 1500);
        for (var i = 0; i < 6; i++)
        {
            var frames = 0;
            var sizes = 0;
            var layout = 0;
            var longest = 0d;
            var start = Now();
            var last = start;
            void Frame(object? sender, EventArgs args)
            {
                var now = Now();
                longest = Math.Max(longest, now - last);
                last = now;
                frames++;
            }
            void Size(object sender, SizeChangedEventArgs args) => sizes++;
            void Layout(object? sender, EventArgs args) => layout++;
            panel.SizeChanged += Size;
            panel.LayoutUpdated += Layout;
            CompositionTarget.Rendering += Frame;
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            Invoke(panel, "ToggleWindowMode", panel, new RoutedEventArgs());
            var click = Now() - start;
            WaitFor(() => !panel.ChangingMode, 3000);
            var elapsed = Now() - start;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            CompositionTarget.Rendering -= Frame;
            panel.LayoutUpdated -= Layout;
            panel.SizeChanged -= Size;
            Console.WriteLine($"switch {i} click={click:F1} elapsed={elapsed:F1} maxGap={Math.Max(longest,Now()-last):F1} frames={frames} sizes={sizes} layouts={layout} allocatedKB={allocated/1024} tiles={Find<LauncherTile>(panel.AppRows).Count()}");
            Pump();
            var pause = Now();
            WaitFor(() => Now() > pause + 120, 1200);
        }
        panel.Hide();
        return 0;
    }

    private static void WaitFor(Func<bool> done, int timeout)
    {
        var limit = Environment.TickCount64 + timeout;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(5) };
        timer.Tick += (_, _) => { if (done() || Environment.TickCount64 >= limit) frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        if (!done()) throw new TimeoutException("performance sample");
    }
}
