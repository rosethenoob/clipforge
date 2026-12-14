using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClipForge.App.Services;
using ClipForge.Core.Help;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>One version on the What's new page.</summary>
public sealed record ReleaseCard(ChangelogRelease Release, bool IsRunning, bool IsNewer)
{
    public string Title => "Version " + Release.VersionText;
    public string Date => Release.Date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture); // in English, like the rest of the app
    public string Status => IsRunning ? "You have this version" : IsNewer ? "Not installed yet" : "";
}

/// <summary>
/// The What's new page: CHANGELOG.md, embedded in the app. When there's an update, its signed file has a newer changelog, and
/// the page shows that one, so people can read what they'd get before they update.
/// </summary>
public sealed partial class ChangelogViewModel : ObservableObject
{
    private readonly UpdateService _updates;
    private readonly IReadOnlyList<ChangelogRelease> _own = Changelog.Parse(LoadOwn());

    [ObservableProperty] private IReadOnlyList<ReleaseCard> _releases = [];

    public ChangelogViewModel(UpdateService updates)
    {
        _updates = updates;
        Refresh();
    }

    public void Refresh()
    {
        var running = UpdateService.RunningVersion;
        var newer = Changelog.Parse(_updates.Update?.Changelog ?? "").Where(r => r.Version > running).ToList();
        // The update file only has the newest releases. The app's own text has all of them up to this version.
        Releases = newer.Concat(_own.Where(r => newer.All(n => n.Version != r.Version)))
            .OrderByDescending(r => r.Version)
            .Select(r => new ReleaseCard(r, r.Version == running, r.Version > running))
            .ToList();
    }

    [RelayCommand]
    private static void OpenRelease(ReleaseCard card) => ShellOpen.Open(UpdateService.Feed.NotesPage(card.Release.Version));

    private static string LoadOwn()
    {
        using var stream = typeof(ChangelogViewModel).Assembly.GetManifestResourceStream("ClipForge.Changelog.md");
        return stream is null ? "" : new StreamReader(stream).ReadToEnd();
    }
}
