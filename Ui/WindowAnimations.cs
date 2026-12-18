using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DesktopOrganizer.Ui;

internal static class WindowAnimations
{
    public static void AnimateOpen(FrameworkElement surface, double fromScale = 0.955, double fromOffsetY = 12, int durationMs = 190)
    {
        if (!SystemTheme.Animate) { CancelAnimations(surface); return; }
        var (scale, translate) = EnsureTransforms(surface);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var moveDuration = TimeSpan.FromMilliseconds(durationMs);
        var fadeDuration = TimeSpan.FromMilliseconds(Math.Max(90, (int)(durationMs * 0.8)));

        surface.BeginAnimation(UIElement.OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);

        surface.Opacity = 0;
        scale.ScaleX = fromScale;
        scale.ScaleY = fromScale;
        translate.Y = fromOffsetY;

        surface.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, fadeDuration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(fromScale, 1, moveDuration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(fromScale, 1, moveDuration) { EasingFunction = ease });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromOffsetY, 0, moveDuration) { EasingFunction = ease });
    }

    public static void CancelAnimations(FrameworkElement surface)
    {
        var (scale, translate) = EnsureTransforms(surface);
        surface.BeginAnimation(UIElement.OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        surface.Opacity = 1;
        scale.ScaleX = 1;
        scale.ScaleY = 1;
        translate.Y = 0;
    }

    public static void AnimateClose(FrameworkElement surface, Action completed, double toScale = 0.965, double toOffsetY = 8, int durationMs = 120)
    {
        if (!SystemTheme.Animate) { CancelAnimations(surface); completed(); return; }
        var (scale, translate) = EnsureTransforms(surface);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var fade = new DoubleAnimation(surface.Opacity, 0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            CancelAnimations(surface);
            completed();
        };

        surface.BeginAnimation(UIElement.OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale.ScaleX, toScale, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale.ScaleY, toScale, duration) { EasingFunction = ease });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(translate.Y, toOffsetY, duration) { EasingFunction = ease });
    }

    private static (ScaleTransform Scale, TranslateTransform Translate) EnsureTransforms(FrameworkElement surface)
    {
        surface.RenderTransformOrigin = new Point(0.5, 0.5);
        if (surface.RenderTransform is TransformGroup { Children.Count: >= 2 } group
            && group.Children[0] is ScaleTransform existingScale
            && group.Children[1] is TranslateTransform existingTranslate)
        {
            return (existingScale, existingTranslate);
        }

        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform(0, 0);
        surface.RenderTransform = new TransformGroup { Children = { scale, translate } };
        return (scale, translate);
    }
}
