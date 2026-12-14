namespace ClipForge.Core.Appearance;

/// <summary>
/// Turns a theme's four colors into every color token the app uses (the names in Tokens.xaml, without "Color").
/// </summary>
/// <remarks>
/// Any four colors have to give a readable app, because people type their own. So text is held to 4.5:1 and edges to
/// 3:1 against the surfaces they sit on, by moving a color toward white or black until it gets there and no further.
/// The background is the exception: it's the color the others are measured against, so one in the middle of the scale,
/// where neither white nor black text reads well, is moved away from the middle first.
/// Colors that sit on top of video or a running game aren't made here. Those stay dark plates with light text.
/// </remarks>
public static class ThemePalette
{
    public const double TextContrast = 4.5;
    public const double EdgeContrast = 3.0;
    /// <summary>Body text gets more than the minimum, which leaves room for muted text between it and the background.</summary>
    private const double BodyContrast = 9;

    public static bool IsDark(string background) => IsDark(ThemeColor.Parse(background));

    // 0.18 is where black and white text have the same contrast.
    private static bool IsDark(ThemeColor background) => background.Luminance < 0.18;

    /// <returns>Token name to "#RRGGBB", or "#AARRGGBB" for tints.</returns>
    public static IReadOnlyDictionary<string, string> Create(Theme theme)
    {
        var background = ThemeColor.Parse(theme.Background);
        var dark = IsDark(background);
        var far = dark ? ThemeColor.White : ThemeColor.Black; // what text moves toward
        var near = dark ? ThemeColor.Black : ThemeColor.White;

        // A dark theme's panels get lighter as they come forward. A light theme's panels get whiter, and its controls darker.
        (ThemeColor Surface, ThemeColor Raised, ThemeColor Control, ThemeColor Hover, ThemeColor Pressed) Surfaces(ThemeColor b) => dark
            ? (b.Mix(far, 0.034), b.Mix(far, 0.068), b.Mix(far, 0.1), b.Mix(far, 0.155), b.Mix(far, 0.06))
            : (b.Mix(near, 0.6), b.Mix(near, 0.9), b.Mix(far, 0.035), b.Mix(far, 0.085), b.Mix(far, 0.13));
        while (far.Mix(background, 0.08).Contrast(Surfaces(background).Control) < BodyContrast && background != near)
            background = background.Mix(near, 0.08) is var next && next.Contrast(near) < 1.02 ? near : next;

        var (surface, raised, control, hover, pressed) = Surfaces(background);
        ThemeColor[] behindText = [background, surface, raised, control];

        var tint = dark ? 0.16 : 0.1;
        var primary = Reach(ThemeColor.Parse(theme.Primary), far, TextContrast, behindText, tint);
        var secondary = Reach(ThemeColor.Parse(theme.Secondary), far, TextContrast, behindText);
        var tertiary = Reach(ThemeColor.Parse(theme.Tertiary), far, TextContrast, behindText, tint);
        var onPrimary = On(primary);
        // Away from the label's color, so a pressed or hovered button never reads worse than a resting one.
        var away = onPrimary.Luminance < 0.5 ? ThemeColor.White : ThemeColor.Black;
        var success = Reach(ThemeColor.Parse("#3DD68C"), far, TextContrast, behindText);
        var warning = Reach(ThemeColor.Parse("#FFC24D"), far, TextContrast, behindText);
        var danger = Reach(ThemeColor.Parse("#FF5C6C"), far, TextContrast, behindText);
        var border = background.Mix(far, 0.135);
        var disabled = background.Mix(far, dark ? 0.38 : 0.42);

        return new Dictionary<string, string>
        {
            ["Background"] = background.ToHex(),
            ["Surface"] = surface.ToHex(),
            ["SurfaceRaised"] = raised.ToHex(),
            ["Control"] = control.ToHex(),
            ["ControlHover"] = hover.ToHex(),
            ["ControlPressed"] = pressed.ToHex(),
            ["Border"] = border.ToHex(),
            ["ControlBorder"] = background.Mix(far, 0.23).ToHex(),
            ["Outline"] = Reach(background.Mix(far, 0.46), far, EdgeContrast, behindText).ToHex(),
            ["Text"] = far.Mix(background, 0.08).ToHex(),
            ["TextMuted"] = Reach(background.Mix(far, 0.6), far, TextContrast, behindText).ToHex(),
            ["TextDisabled"] = disabled.ToHex(),
            ["Accent"] = primary.ToHex(),
            ["AccentHover"] = primary.Mix(away, 0.16).ToHex(),
            ["AccentPressed"] = primary.Mix(away, 0.06).ToHex(),
            ["OnAccent"] = onPrimary.ToHex(),
            ["AccentSoft"] = primary.ToHex(tint),
            ["Secondary"] = secondary.ToHex(),
            ["SecondaryHover"] = secondary.Mix(far, 0.2).ToHex(),
            ["OnSecondary"] = On(secondary).ToHex(),
            ["Tertiary"] = tertiary.ToHex(),
            ["TertiarySoft"] = tertiary.ToHex(tint),
            ["Success"] = success.ToHex(),
            ["SuccessSoft"] = success.ToHex(0.12),
            ["Warning"] = warning.ToHex(),
            ["WarningSoft"] = warning.ToHex(0.12),
            ["OnWarning"] = On(warning).ToHex(),
            ["Danger"] = danger.ToHex(),
            ["DangerSoft"] = danger.ToHex(0.14),
            ["OnDanger"] = On(danger).ToHex(),
            ["ViewerAccent"] = Reach(primary, ThemeColor.White, TextContrast, [ThemeColor.Black]).ToHex(),
            ["TimelinePanel"] = surface.ToHex(),
            ["TimelineLane"] = (dark ? background.Mix(surface, 0.5) : control).ToHex(),
            ["TimelineRuler"] = raised.ToHex(),
            ["TimelineLine"] = border.ToHex(),
            ["TimelineTick"] = disabled.ToHex(),
            ["TimelineRange"] = primary.ToHex(0.3),
            ["TimelineEmpty"] = (dark ? control : pressed).ToHex(),
            ["TimelineSelection"] = far.ToHex(),
        };
    }

    /// <summary>Near black or near white with a little of the color in it, whichever reads better on it.</summary>
    private static ThemeColor On(ThemeColor color)
    {
        var plain = color.Contrast(ThemeColor.Black) >= color.Contrast(ThemeColor.White) ? ThemeColor.Black : ThemeColor.White;
        var tinted = plain.Mix(color, 0.08);
        return tinted.Contrast(color) >= TextContrast ? tinted : plain;
    }

    /// <summary>The color itself if it has the contrast against all of them, or the closest shade toward white or black that does.</summary>
    /// <param name="tint">Also has to stand out on a wash of itself this strong, as on a selected button, which has an outline too. 0 = never drawn that way.</param>
    private static ThemeColor Reach(ThemeColor color, ThemeColor toward, double contrast, IReadOnlyCollection<ThemeColor> against, double tint = 0)
    {
        const int steps = 100;
        for (var step = 0; step < steps; step++)
        {
            // Rounded first: the app draws the hex value, and rounding can cost the last hundredth.
            var candidate = ThemeColor.Parse(color.Mix(toward, step / (double)steps).ToHex());
            if (against.All(a => candidate.Contrast(ThemeColor.Parse(a.ToHex())) >= contrast && candidate.Contrast(a.Mix(candidate, tint)) >= EdgeContrast))
                return candidate;
        }
        return toward;
    }
}
