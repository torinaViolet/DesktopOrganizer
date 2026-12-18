using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopOrganizer.Ui;

public partial class DockView
{
    private readonly DispatcherTimer _activity = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };
    private bool _checking;
    private HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(Button Button, ScaleTransform Scale, TranslateTransform Lift)> _buttons = [];

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            else foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private void TrackPointer(object sender, MouseEventArgs e)
    {
        var point = e.GetPosition(this);
        if (IsMouseOver && Mouse.Captured is null && new Rect(RenderSize).Contains(point))
            Magnify(point.X);
    }
    internal void ResetHover() => Magnify(null);
    private void LeaveStrip(object sender, MouseEventArgs e) => ResetHover();

    private void Magnify(double? cursor)
    {
        if (_buttons.Count == 0)
        {
            foreach (var button in Descendants<Button>(this).Where(b => b.IsVisible))
            {
                if (button.Template?.FindName("IconScale", button) is ScaleTransform scale
                    && button.Template.FindName("IconLift", button) is TranslateTransform lift)
                    _buttons.Add((button, scale, lift));
            }
        }

        foreach (var (button, scale, lift) in _buttons)
        {
            if (!IsAncestorOf(button)) continue;
            var center = button.TranslatePoint(new Point(button.ActualWidth / 2, 0), this).X;
            var dx = cursor.HasValue ? center - cursor.Value : 1000;
            var near = Math.Abs(dx);
            var factor = SystemTheme.Animate && cursor.HasValue
                ? _controller.VisualSettings.DockWave
                    ? near > 120 ? 0 : 0.5 * (1 + Math.Cos(near * Math.PI / 120))
                    : button.IsMouseOver ? 1 : 0
                : 0;
            var offset = _controller.VisualSettings.DockWave ? 11 * Math.Sign(dx) * Math.Sin(Math.Min(1, near / 145) * Math.PI) : 0;
            Move(scale, ScaleTransform.ScaleXProperty, 1 + 0.24 * factor);
            Move(scale, ScaleTransform.ScaleYProperty, 1 + 0.24 * factor);
            Move(lift, TranslateTransform.YProperty, -10 * factor);
            Move(lift, TranslateTransform.XProperty, SystemTheme.Animate ? offset : 0);
        }
    }

    private static void Move(Animatable target, DependencyProperty property, double to)
    {
        if (Math.Abs((double)target.GetAnimationBaseValue(property) - to) < 0.001) return;
        var from = (double)target.GetValue(property);
        target.SetValue(property, to);
        target.BeginAnimation(property, SystemTheme.Animate
            ? new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(125))
            {
                FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            } : null);
    }

    private async void RefreshActivity()
    {
        if (_checking || !_controller.VisualSettings.RunningDots || !IsVisible) return;
        var candidates = FixedApps.Items.Cast<AppCard>().Concat(RightApps.Items.Cast<AppCard>())
            .Select(c => c.App.Executable?.Path).OfType<string>().ToArray();
        if (candidates.Length == 0) return;
        _checking = true;
        try
        {
            _running = await Task.Run(() => VisiblePrograms(candidates));
            if (IsLoaded) ApplyActivity();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
        finally { _checking = false; }
    }

    private static HashSet<string> VisiblePrograms(string[] paths)
    {
        var names = paths.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (names.Contains(process.ProcessName) && process.MainWindowHandle != IntPtr.Zero
                        && process.MainModule?.FileName is { } path) matches.Add(path);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        return matches;
    }

    private void ApplyActivity()
    {
        foreach (var list in new[] { FixedApps, RightApps })
        {
            for (var i = 0; i < list.Items.Count; i++)
            {
                if (list.ItemContainerGenerator.ContainerFromIndex(i) is not ContentPresenter presenter ||
                    presenter.ContentTemplate?.FindName("RunningDot", presenter) is not Border dot) continue;
                dot.Visibility = _controller.VisualSettings.RunningDots && list.Items[i] is AppCard { App.Executable.Path: var path }
                    && _running.Contains(path) ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }
}
