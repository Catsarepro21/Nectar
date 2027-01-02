using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Nectar.WinUI.Services;

namespace Nectar.WinUI.Interop;

/// <summary>
/// GPU-first Microsoft.UI.Composition spring and micro-interaction toolkit.
/// All animations run on the compositor thread at native display refresh rate (60-240 Hz),
/// honor DisplayMotionHelper.IsReducedMotionEnabled(), and balance compositor clock boosts.
/// </summary>
internal static class MotionKit
{
    public const float SnappyDamping = 0.82f;
    public const int SnappyPeriodMs = 42;

    public const float IslandExpandDamping = 0.76f;
    public const int IslandExpandPeriodMs = 48;

    public const float IslandCollapseDamping = 0.98f;
    public const int IslandCollapsePeriodMs = 42;

    public const float SelectionGlideDamping = 0.84f;
    public const int SelectionGlidePeriodMs = 36;

    public const float MicroPressDamping = 0.78f;
    public const int MicroPressPeriodMs = 32;

    public static SpringVector3NaturalMotionAnimation SnappySpring(Compositor compositor, Vector3 finalValue)
    {
        var spring = compositor.CreateSpringVector3Animation();
        spring.DampingRatio = SnappyDamping;
        spring.Period = TimeSpan.FromMilliseconds(SnappyPeriodMs);
        spring.FinalValue = finalValue;
        return spring;
    }

    public static SpringScalarNaturalMotionAnimation SnappyScalarSpring(Compositor compositor, float finalValue)
    {
        var spring = compositor.CreateSpringScalarAnimation();
        spring.DampingRatio = SnappyDamping;
        spring.Period = TimeSpan.FromMilliseconds(SnappyPeriodMs);
        spring.FinalValue = finalValue;
        return spring;
    }

    public static SpringVector3NaturalMotionAnimation IslandExpandSpring(Compositor compositor, Vector3 finalValue)
    {
        var spring = compositor.CreateSpringVector3Animation();
        spring.DampingRatio = IslandExpandDamping;
        spring.Period = TimeSpan.FromMilliseconds(IslandExpandPeriodMs);
        spring.FinalValue = finalValue;
        return spring;
    }

    public static SpringVector3NaturalMotionAnimation IslandCollapseSpring(Compositor compositor, Vector3 finalValue)
    {
        var spring = compositor.CreateSpringVector3Animation();
        spring.DampingRatio = IslandCollapseDamping;
        spring.Period = TimeSpan.FromMilliseconds(IslandCollapsePeriodMs);
        spring.FinalValue = finalValue;
        return spring;
    }

    public static SpringVector3NaturalMotionAnimation SelectionGlideSpring(Compositor compositor, Vector3 finalValue)
    {
        var spring = compositor.CreateSpringVector3Animation();
        spring.DampingRatio = SelectionGlideDamping;
        spring.Period = TimeSpan.FromMilliseconds(SelectionGlidePeriodMs);
        spring.FinalValue = finalValue;
        return spring;
    }

    public static SpringScalarNaturalMotionAnimation SelectionGlideScalarSpring(Compositor compositor, float finalValue)
    {
        var spring = compositor.CreateSpringScalarAnimation();
        spring.DampingRatio = SelectionGlideDamping;
        spring.Period = TimeSpan.FromMilliseconds(SelectionGlidePeriodMs);
        spring.FinalValue = finalValue;
        return spring;
    }

    public static SpringVector3NaturalMotionAnimation MicroPressSpring(Compositor compositor, Vector3 finalValue)
    {
        var spring = compositor.CreateSpringVector3Animation();
        spring.DampingRatio = MicroPressDamping;
        spring.Period = TimeSpan.FromMilliseconds(MicroPressPeriodMs);
        spring.FinalValue = finalValue;
        return spring;
    }

    public static void AttachImplicitOffsetAndScale(
        UIElement element,
        float dampingRatio = SnappyDamping,
        int periodMs = SnappyPeriodMs)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            if (DisplayMotionHelper.IsReducedMotionEnabled())
            {
                visual.ImplicitAnimations = null;
                return;
            }

            var compositor = visual.Compositor;
            var implicitAnims = compositor.CreateImplicitAnimationCollection();

            var offsetSpring = compositor.CreateSpringVector3Animation();
            offsetSpring.Target = "Offset";
            offsetSpring.DampingRatio = Math.Clamp(dampingRatio, 0.2f, 1.0f);
            offsetSpring.Period = TimeSpan.FromMilliseconds(Math.Max(16, periodMs));

            var scaleSpring = compositor.CreateSpringVector3Animation();
            scaleSpring.Target = "Scale";
            scaleSpring.DampingRatio = Math.Clamp(dampingRatio, 0.2f, 1.0f);
            scaleSpring.Period = TimeSpan.FromMilliseconds(Math.Max(16, periodMs));

            implicitAnims["Offset"] = offsetSpring;
            implicitAnims["Scale"] = scaleSpring;
            visual.ImplicitAnimations = implicitAnims;
        }
        catch { }
    }

    public static void EnsureCenterPoint(UIElement element, float normalizedX = 0.5f, float normalizedY = 0.5f)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            if (element is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                visual.CenterPoint = new Vector3(
                    (float)(fe.ActualWidth * normalizedX),
                    (float)(fe.ActualHeight * normalizedY),
                    0f);
            }
            else if (visual.Size.X > 0 && visual.Size.Y > 0)
            {
                visual.CenterPoint = new Vector3(
                    visual.Size.X * normalizedX,
                    visual.Size.Y * normalizedY,
                    0f);
            }
        }
        catch { }
    }

    public static void AnimateSurfaceEnter(
        UIElement element,
        Vector3 fromOffset,
        float fromScale = 0.96f,
        bool useIslandExpand = false, bool initialize = true, float originY = .5f)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            EnsureCenterPoint(element, .5f, originY);

            if (DisplayMotionHelper.IsReducedMotionEnabled() || App.GamingMode.IsActive)
            {
                visual.StopAnimation("Translation");
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
                element.Opacity = 1.0;
                return;
            }

            var compositor = visual.Compositor;
            element.Opacity = 1.0;
            if (initialize)
            {
                visual.Properties.InsertVector3("Translation", fromOffset);
                float boundedScale = Math.Clamp(fromScale, .88f, 1f);
                visual.Scale = new Vector3(boundedScale, boundedScale, 1f);
                visual.Opacity = 0f;
            }

            DisplayMotionHelper.BeginCompositorClockBoost();
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => DisplayMotionHelper.EndCompositorClockBoost();

            var translateSpring = useIslandExpand
                ? IslandExpandSpring(compositor, Vector3.Zero)
                : SnappySpring(compositor, Vector3.Zero);
            var scaleSpring = useIslandExpand
                ? IslandExpandSpring(compositor, Vector3.One)
                : SnappySpring(compositor, Vector3.One);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(135));
            fade.InsertKeyFrame(1f, 1f, compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f)));

            visual.StartAnimation("Translation", translateSpring);
            visual.StartAnimation("Scale", scaleSpring);
            visual.StartAnimation("Opacity", fade);

            batch.End();
        }
        catch
        {
            element.Opacity = 1.0;
        }
    }

    public static void AnimateSurfaceExit(
        UIElement element,
        Vector3 toOffset,
        float toScale = 0.96f,
        Action? onCompleted = null)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            EnsureCenterPoint(element);

            if (DisplayMotionHelper.IsReducedMotionEnabled())
            {
                visual.StopAnimation("Translation");
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Scale = Vector3.One;
                visual.Opacity = 0f;
                onCompleted?.Invoke();
                return;
            }

            var compositor = visual.Compositor;
            var duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(105));
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(1f, 1f));

            DisplayMotionHelper.BeginCompositorClockBoost();
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                DisplayMotionHelper.EndCompositorClockBoost();
                onCompleted?.Invoke();
            };

            var translate = compositor.CreateVector3KeyFrameAnimation();
            translate.Duration = duration;
            translate.InsertKeyFrame(1f, toOffset, ease);

            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = duration;
            scale.InsertKeyFrame(1f, new Vector3(toScale, toScale, 1f), ease);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = duration;
            fade.InsertKeyFrame(1f, 0f, ease);

            visual.StartAnimation("Translation", translate);
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", fade);

            batch.End();
        }
        catch
        {
            onCompleted?.Invoke();
        }
    }

    /// <summary>
    /// Subtle directional slide + 0.985 -> 1.0 scale + opacity crossfade so tab/panel content
    /// transitions smoothly on the GPU without snapping harshly.
    /// </summary>
    public static void AnimateContentCrossfade(UIElement incoming, UIElement? outgoing, int slideDirectionX)
    {
        try
        {
            if (outgoing is not null && !ReferenceEquals(outgoing, incoming))
            {
                outgoing.Visibility = Visibility.Collapsed;
            }

            incoming.Visibility = Visibility.Visible;
            ElementCompositionPreview.SetIsTranslationEnabled(incoming, true);
            var visual = ElementCompositionPreview.GetElementVisual(incoming);
            EnsureCenterPoint(incoming, .5f, 0f);

            if (DisplayMotionHelper.IsReducedMotionEnabled())
            {
                visual.StopAnimation("Translation");
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
                incoming.Opacity = 1.0;
                return;
            }

            int dir = Math.Clamp(slideDirectionX, -1, 1);
            float nudgeX = dir == 0 ? 0f : dir * 14f;
            float nudgeY = dir == 0 ? 5f : 0f;

            var compositor = visual.Compositor;
            incoming.Opacity = 1.0;
            visual.Properties.InsertVector3("Translation", new Vector3(nudgeX, nudgeY, 0f));
            visual.Scale = new Vector3(0.985f, 0.985f, 1f);
            visual.Opacity = 0f;

            DisplayMotionHelper.BeginCompositorClockBoost();
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => DisplayMotionHelper.EndCompositorClockBoost();

            var translateSpring = SelectionGlideSpring(compositor, Vector3.Zero);
            var scaleSpring = SelectionGlideSpring(compositor, Vector3.One);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(125));
            fade.InsertKeyFrame(1f, 1f, compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f)));

            visual.StartAnimation("Translation", translateSpring);
            visual.StartAnimation("Scale", scaleSpring);
            visual.StartAnimation("Opacity", fade);

            batch.End();
        }
        catch
        {
            incoming.Visibility = Visibility.Visible;
            incoming.Opacity = 1.0;
        }
    }

    public static void AnimateMicroPress(UIElement element, bool pressed, float pressedScale = 0.94f)
    {
        float target = pressed ? pressedScale : 1f;
        AnimateSpringScale(element, new Vector3(target, target, 1f), useMicroPress: true);
    }

    public static void AnimateSpringScale(
        UIElement element,
        Vector3 targetScale,
        Vector3? centerPoint = null,
        bool useIslandExpand = false,
        bool useMicroPress = false)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            if (centerPoint.HasValue)
            {
                visual.CenterPoint = centerPoint.Value;
            }
            else
            {
                EnsureCenterPoint(element);
            }

            if (DisplayMotionHelper.IsReducedMotionEnabled())
            {
                visual.StopAnimation("Scale");
                visual.Scale = targetScale;
                return;
            }

            var compositor = visual.Compositor;
            var spring = useMicroPress
                ? MicroPressSpring(compositor, targetScale)
                : useIslandExpand
                    ? IslandExpandSpring(compositor, targetScale)
                    : SnappySpring(compositor, targetScale);
            visual.StartAnimation("Scale", spring);
        }
        catch { }
    }

    public static void AnimateSpringTranslation(
        UIElement element,
        Vector3 targetTranslation,
        bool useSelectionGlide = false,
        bool useIslandCollapse = false)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);

            if (DisplayMotionHelper.IsReducedMotionEnabled())
            {
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", targetTranslation);
                return;
            }

            var compositor = visual.Compositor;
            var spring = useSelectionGlide
                ? SelectionGlideSpring(compositor, targetTranslation)
                : useIslandCollapse
                    ? IslandCollapseSpring(compositor, targetTranslation)
                    : SnappySpring(compositor, targetTranslation);
            visual.StartAnimation("Translation", spring);
        }
        catch { }
    }
    public static void SpringContent(UIElement element, bool show, Vector3 origin, TimeSpan duration, bool initialize = false)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = origin;
        float scale = show ? 1f : (float)PhoneHandoffMath.MinimumScale;
        if (duration <= TimeSpan.Zero)
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Scale = new Vector3(scale, scale, 1);
            visual.Opacity = show ? 1 : 0;
            return;
        }
        if (initialize)
        {
            visual.Scale = new Vector3((float)PhoneHandoffMath.MinimumScale, (float)PhoneHandoffMath.MinimumScale, 1);
            visual.Opacity = 0;
        }
        var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.FinalValue = new Vector3(scale, scale, 1);
        spring.DampingRatio = show ? (float)SpringMath.ExpandZeta : (float)SpringMath.CollapseZeta;
        spring.Period = TimeSpan.FromMilliseconds(65);
        visual.StartAnimation("Scale", spring);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = duration;
        fade.InsertKeyFrame(1, show ? 1 : 0);
        visual.StartAnimation("Opacity", fade);
    }

    public static void SweepAcross(UIElement element, bool active)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Translation");
        element.Opacity = 1;
        Sweep(element, active);
        if (!active || DisplayMotionHelper.IsReducedMotionEnabled() || App.GamingMode.IsActive)
        {
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }
        var glide = visual.Compositor.CreateVector3KeyFrameAnimation();
        glide.Duration = TimeSpan.FromMilliseconds(1150);
        glide.IterationBehavior = AnimationIterationBehavior.Forever;
        glide.InsertKeyFrame(0, new Vector3(-7, 0, 0));
        glide.InsertKeyFrame(1, new Vector3(7, 0, 0));
        visual.StartAnimation("Translation", glide);
    }

    public static void Sweep(UIElement element, bool active)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        if (!active || DisplayMotionHelper.IsReducedMotionEnabled() || App.GamingMode.IsActive)
        {
            visual.Opacity = 0;
            return;
        }
        var pulse = visual.Compositor.CreateScalarKeyFrameAnimation();
        pulse.Duration = TimeSpan.FromMilliseconds(1150);
        pulse.IterationBehavior = AnimationIterationBehavior.Forever;
        pulse.InsertKeyFrame(0, .08f);
        pulse.InsertKeyFrame(.5f, .72f);
        pulse.InsertKeyFrame(1, .08f);
        visual.StartAnimation("Opacity", pulse);
    }
}
