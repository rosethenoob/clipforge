using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ClipForge.App.Themes;

/// <summary>
/// The app's animations that aren't plain template triggers: things that appear,
/// a status icon that changes, and scrolling to a place.
/// </summary>
/// <remarks>
/// Every length comes from the <c>MotionFast</c> and <c>MotionEnter</c> tokens. They
/// are zero in the simple layout and when Windows' animation effects are off, and
/// then nothing here starts a clock at all.
///
/// Only opacity and transforms move, so a running animation never repeats layout,
/// and none of them loop: an endless one would keep WPF rendering behind the game.
/// Each starts from an offset and ends at the element's own value with
/// FillBehavior.Stop, so an interrupted animation can't leave anything half faded.
/// </remarks>
public static class UiMotion
{
    private const double PulseFrom = 0.6;

    private static readonly IEasingFunction s_easeOut = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction s_overshoot = Freeze(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 });

    /// <summary>
    /// Fades the element in each time it becomes visible, moving it this many pixels
    /// down (negative) or up (positive) into place. Zero is a fade on the spot.
    /// </summary>
    public static readonly DependencyProperty EnterFromProperty = DependencyProperty.RegisterAttached(
        "EnterFrom", typeof(double), typeof(UiMotion), new PropertyMetadata(double.NaN, OnEnterFromChanged));

    public static double GetEnterFrom(DependencyObject element) => (double)element.GetValue(EnterFromProperty);
    public static void SetEnterFrom(DependencyObject element, double value) => element.SetValue(EnterFromProperty, value);

    /// <summary>Bind a state to this and the element pops when the state changes. The first value doesn't count.</summary>
    public static readonly DependencyProperty PulseOnProperty = DependencyProperty.RegisterAttached(
        "PulseOn", typeof(object), typeof(UiMotion), new PropertyMetadata(null, OnPulseOnChanged));

    public static object? GetPulseOn(DependencyObject element) => element.GetValue(PulseOnProperty);
    public static void SetPulseOn(DependencyObject element, object? value) => element.SetValue(PulseOnProperty, value);

    // A ScrollViewer's offset is read-only, so the animation drives this and the callback scrolls.
    private static readonly DependencyProperty ScrollOffsetProperty = DependencyProperty.RegisterAttached(
        "ScrollOffset", typeof(double), typeof(UiMotion),
        new PropertyMetadata(0d, (d, e) => ((ScrollViewer)d).ScrollToVerticalOffset((double)e.NewValue)));

    // Identifies the newest scroll of a viewer.
    private static readonly DependencyProperty ScrollTokenProperty = DependencyProperty.RegisterAttached("ScrollToken", typeof(object), typeof(UiMotion));

    /// <summary>Fades and slides an element in now. For things that are shown again without being hidden first.</summary>
    public static void PlayEnter(FrameworkElement element, double from)
    {
        if (Length("MotionEnter") is not { } length)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null); // in case it's being held clear (see OnIsVisibleChanged)
            return;
        }
        element.BeginAnimation(UIElement.OpacityProperty, To(0, length, s_easeOut));
        if (from != 0 && TransformOf<TranslateTransform>(element) is { } slide)
            slide.BeginAnimation(TranslateTransform.YProperty, To(from, length, s_easeOut));
    }

    /// <summary>Fades an element out, then calls <paramref name="done"/>, which should hide it.</summary>
    public static void PlayExit(UIElement element, Action done)
    {
        if (Length("MotionFast") is not { } length)
        {
            done();
            return;
        }
        var fade = new DoubleAnimation(0, length) { FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) => done();
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>Slides a width from what it was to what it now is. Costs a layout per frame, so only for a single click.</summary>
    public static void PlayWidth(FrameworkElement element, double from)
    {
        if (Length("MotionEnter") is { } length)
            element.BeginAnimation(FrameworkElement.WidthProperty, To(from, length, s_easeOut));
    }

    /// <summary>
    /// Scrolls to an offset, then calls <paramref name="done"/> once the page is there.
    /// A second call while the first is still scrolling takes over, and only its own done runs.
    /// </summary>
    public static void ScrollTo(ScrollViewer viewer, double offset, Action done)
    {
        var token = new object();
        viewer.SetValue(ScrollTokenProperty, token);
        void Arrive()
        {
            viewer.ScrollToVerticalOffset(offset);
            viewer.UpdateLayout(); // raises ScrollChanged before done runs
            done();
        }

        offset = Math.Clamp(offset, 0, viewer.ScrollableHeight);
        if (Length("MotionEnter") is not { } length || !viewer.IsVisible)
        {
            Arrive();
            return;
        }
        var scroll = new DoubleAnimation(viewer.VerticalOffset, offset, length) { EasingFunction = s_easeOut, FillBehavior = FillBehavior.Stop };
        scroll.Completed += (_, _) =>
        {
            if (!ReferenceEquals(viewer.GetValue(ScrollTokenProperty), token))
                return;
            // The property falls back to its old base value here, which scrolls; Arrive puts that right.
            viewer.ClearValue(ScrollOffsetProperty);
            Arrive();
        };
        viewer.BeginAnimation(ScrollOffsetProperty, scroll);
    }

    private static void OnEnterFromChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;
        // IsVisibleChanged and not Loaded: it also covers tabs, banners and drop-downs, which load once and are then shown again.
        element.IsVisibleChanged -= OnIsVisibleChanged;
        if (double.IsNaN((double)e.NewValue))
            return;
        element.IsVisibleChanged += OnIsVisibleChanged;
        // A template puts its root element in the tree before setting its properties, so that one is already visible.
        if (element.IsVisible)
            EnterWhenReady(element);
    }

    private static void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            EnterWhenReady((FrameworkElement)sender);
    }

    private static void EnterWhenReady(FrameworkElement element)
    {
        if (Length("MotionEnter") is null)
            return;
        // Building a page can take longer than the whole animation, whose clock would already be running: it would be
        // over before the first frame. So hold it clear, and start once layout and the first render are done.
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, TimeSpan.Zero));
        element.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => PlayEnter(element, GetEnterFrom(element)));
    }

    private static void OnPulseOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement { IsLoaded: true } element || e.OldValue is null || Length("MotionEnter") is not { } length)
            return;
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        if (TransformOf<ScaleTransform>(element) is not { } scale)
            return;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, To(PulseFrom, length, s_overshoot));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, To(PulseFrom, length, s_overshoot));
    }

    /// <summary>From an offset to whatever the property's own value is.</summary>
    private static DoubleAnimation To(double from, Duration length, IEasingFunction ease) =>
        new() { From = from, Duration = length, EasingFunction = ease, FillBehavior = FillBehavior.Stop };

    /// <summary>The element's transform, added if it has none. Null if it has another kind, which is then left alone.</summary>
    private static T? TransformOf<T>(UIElement element) where T : Transform, new()
    {
        if (element.RenderTransform is T { IsFrozen: false } existing)
            return existing;
        if (element.RenderTransform is { } other && !other.Value.IsIdentity)
            return null;
        var added = new T();
        element.RenderTransform = added;
        return added;
    }

    /// <summary>The token's length, or null when animations are off.</summary>
    private static Duration? Length(string token) =>
        Application.Current?.TryFindResource(token) is Duration { HasTimeSpan: true } length && length.TimeSpan > TimeSpan.Zero ? length : null;

    private static EasingFunctionBase Freeze(EasingFunctionBase ease)
    {
        ease.Freeze();
        return ease;
    }
}
