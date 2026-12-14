namespace ClipForge.Core.Appearance;

public enum ThemeCorners { Square, Rounded, Round }

/// <summary>What a theme is made of. <see cref="ThemePalette"/> works every other shade out from these.</summary>
/// <param name="Background">The window behind everything. Light or dark decides the whole theme.</param>
/// <param name="Primary">Main buttons, the current choice and focus.</param>
/// <param name="Secondary">Sliders, progress bars and check boxes.</param>
/// <param name="Tertiary">The current page in the menu, badges and small notes.</param>
public sealed record Theme(
    string Id, string Name, string Background, string Primary, string Secondary, string Tertiary, ThemeCorners Corners = ThemeCorners.Rounded)
{
    /// <summary>The look ClipForge was designed with. It uses the colors in Tokens.xaml as they are.</summary>
    public const string DarkId = "dark";

    public bool SameLook(Theme other) => this with { Id = other.Id, Name = other.Name } == other;
}

public sealed record ThemeGroup(string Name, IReadOnlyList<Theme> Themes);

/// <summary>The themes that come with ClipForge. The game ones borrow a game's colors, nothing else from it.</summary>
public static class Themes
{
    public static IReadOnlyList<ThemeGroup> Groups { get; } =
    [
        new("Basics",
        [
            new(Theme.DarkId, "Dark Mode", "#050506", "#FF7A33", "#FF7A33", "#FF7A33"),
            new("light", "Light Mode", "#EFF1F4", "#B8400A", "#1E6BB1", "#7443C9"),
            new("high-contrast", "High Contrast", "#000000", "#FFE600", "#00E5FF", "#7CFF6B", ThemeCorners.Square),
        ]),
        new("Games",
        [
            new("cyberpunk", "Cyberpunk 2077", "#0B0B12", "#FCEE0A", "#02D7F2", "#FF3B6B", ThemeCorners.Square),
            new("the-finals", "THE FINALS", "#120B0E", "#FF4262", "#FFC93C", "#F4F0E8", ThemeCorners.Square),
            new("minecraft", "Minecraft", "#1B1713", "#6CC349", "#4FD5DE", "#E0A96D", ThemeCorners.Square),
            new("rocket-league", "Rocket League", "#081229", "#2F9BFF", "#FF8A24", "#9AD8FF", ThemeCorners.Round),
            new("apex", "Apex Legends", "#15100E", "#FF523F", "#FFB547", "#8FD0DE"),
            new("hollow-knight", "Hollow Knight", "#0B111C", "#BFDCF5", "#6FA8D6", "#F59A4A", ThemeCorners.Round),
            new("portal", "Portal", "#EEF1F2", "#A94F00", "#006CB1", "#4F5F69"),
            new("stardew", "Stardew Valley", "#FBEED3", "#A3481C", "#387532", "#2766A8", ThemeCorners.Round),
        ]),
        new("Moods",
        [
            new("emo", "Emo", "#0A090B", "#EF4F6B", "#A06FEC", "#B9B4C2", ThemeCorners.Square),
            new("e-kitten", "E-Kitten", "#FFEFF6", "#C12C70", "#794DD9", "#0A7488", ThemeCorners.Round),
            new("synthwave", "Synthwave", "#180D2B", "#FF5BD6", "#35E0EE", "#FFB65C"),
            new("terminal", "Terminal", "#030A05", "#35F06A", "#9BF7B5", "#FFE066", ThemeCorners.Square),
            new("royal", "Royal", "#130B22", "#F3C352", "#AC86FF", "#FF86B9"),
        ]),
        new("Calm",
        [
            new("midnight", "Midnight", "#0B1020", "#83A8FF", "#6AD2DF", "#C6ABFF", ThemeCorners.Round),
            new("forest", "Forest", "#0E1511", "#7FCB83", "#DDB56B", "#8ECBB8"),
            new("matcha", "Matcha", "#F0F4E6", "#477525", "#80622A", "#27746E", ThemeCorners.Round),
            new("lavender", "Lavender", "#F3EFFB", "#6C43C4", "#B23882", "#286DA4", ThemeCorners.Round),
        ]),
    ];

    public static IReadOnlyList<Theme> All { get; } = Groups.SelectMany(g => g.Themes).ToList();

    public static Theme Dark { get; } = All.First(t => t.Id == Theme.DarkId);
}
