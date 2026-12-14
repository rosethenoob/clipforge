using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClipForge.App.Services;
using ClipForge.Core.Help;
using ClipForge.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>A button on a topic that opens the part of ClipForge it's about.</summary>
public sealed record GuidePlace(string Label, Page Page, string? SettingsSection);

/// <summary>
/// The Help page: topic cards, a search over the whole guide, and one topic at a time. The text is docs/USER_GUIDE.md,
/// embedded in the app, so it matches this version and works offline. The view draws <see cref="Topic"/>.
/// </summary>
public sealed partial class GuideViewModel : ObservableObject
{
    private const string ResourceName = "ClipForge.UserGuide.md";
    private const string SettingsPath = "Settings > ";

    private readonly AppServices _services;
    private readonly GuideBook _book = GuideBook.Parse(LoadGuide());
    private string _sectionToShow = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStart), nameof(IsSearching), nameof(Previous), nameof(Next), nameof(Places), nameof(Sections), nameof(BackLabel))]
    private GuideTopic? _topic;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStart), nameof(IsSearching), nameof(BackLabel))]
    private string _search = "";

    [ObservableProperty] private IReadOnlyList<GuideHit> _hits = [];
    [ObservableProperty] private string _searchNote = "";

    public GuideViewModel(AppServices services) => _services = services;

    public IReadOnlyList<GuideGroup> Groups => _book.Groups;

    /// <summary>One of three things is on the page: the topic cards, search results, or a topic.</summary>
    public bool IsStart => Topic is null && !HasSearch;
    public bool IsSearching => Topic is null && HasSearch;
    private bool HasSearch => !string.IsNullOrWhiteSpace(Search);
    public string BackLabel => HasSearch ? "Back to results" : "All topics";

    public GuideTopic? Previous => Neighbor(-1);
    public GuideTopic? Next => Neighbor(1);

    /// <summary>The headings of the topic, for jumping. Empty when it's short enough to have none.</summary>
    public IReadOnlyList<GuideSection> Sections => Topic is { Sections.Count: > 1 } topic ? topic.Sections.Skip(1).ToList() : [];

    public IReadOnlyList<GuidePlace> Places => Topic?.Pages.Select(PlaceOf).OfType<GuidePlace>().ToList() ?? [];

    /// <summary>Asks the view to scroll to a section of the topic it's showing.</summary>
    public event Action<string>? JumpRequested;

    /// <summary>A button or link that leads out of the guide was pressed.</summary>
    public event Action<Page, string?>? PlaceRequested;

    private static string LoadGuide()
    {
        using var stream = typeof(GuideViewModel).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
            return "## Help is missing\n\nThis copy of ClipForge doesn't include the guide. You'll find USER_GUIDE.md next to ClipForge.exe.";
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private GuideTopic? Neighbor(int step)
    {
        if (Topic is null)
            return null;
        var index = _book.Topics.ToList().IndexOf(Topic) + step;
        return index >= 0 && index < _book.Topics.Count ? _book.Topics[index] : null;
    }

    partial void OnSearchChanged(string value)
    {
        Topic = null; // typing from inside a topic shows the results
        Hits = _book.Search(value);
        SearchNote = !HasSearch ? ""
            : Hits.Count == 0 ? "Nothing in Help mentions that. Try fewer or different words."
            : Hits.Count == 1 ? "1 result" : $"{Hits.Count} results";
    }

    /// <summary>Opens a topic, or a section of one, by its id.</summary>
    [RelayCommand]
    private void Open(string id)
    {
        if (_book.Find(id) is not { } found)
            return;
        _sectionToShow = found.Section == found.Topic.Sections[0] ? "" : found.Section.Id;
        if (Topic != found.Topic)
            Topic = found.Topic; // the view draws it, then takes SectionToShow
        else
            JumpRequested?.Invoke(TakeSection());
    }

    /// <summary>The section to scroll to once the topic is drawn. Empty = the top.</summary>
    public string TakeSection()
    {
        var section = _sectionToShow;
        _sectionToShow = "";
        return section;
    }

    [RelayCommand]
    private void Back() => Topic = null;

    [RelayCommand]
    private void ClearSearch() => Search = "";

    [RelayCommand]
    private void GoTo(GuidePlace place) => PlaceRequested?.Invoke(place.Page, place.SettingsSection);

    /// <summary>F1: the topic about the page that's open, or the start if there isn't one.</summary>
    public void OpenFor(Page page)
    {
        Search = "";
        if (_book.ForPage(page.ToString()) is { } topic)
            Open(topic.Id);
        else
            Topic = null;
    }

    /// <summary>What a link leads to: another topic ("#library") or a place in the app.</summary>
    public void Follow(string link)
    {
        if (link.StartsWith('#'))
            Open(link[1..]);
        else if (PlaceOf(link) is { } place)
            GoTo(place);
    }

    /// <summary>Bold text such as "Settings > Storage > Advanced" doubles as a link. Null if the text isn't a path like that.</summary>
    public static string? LinkOf(string boldText) =>
        boldText.StartsWith(SettingsPath, StringComparison.Ordinal) ? "Settings/" + boldText.Split(" > ")[1] : null;

    /// <summary>"Preview" or "Settings/Storage".</summary>
    private static GuidePlace? PlaceOf(string path)
    {
        var parts = path.Split('/', 2);
        if (!Enum.TryParse<Page>(parts[0], out var page))
            return null;
        var section = parts.Length > 1 ? parts[1] : null;
        var name = page switch { Page.Clips => "the Library", Page.Editor => "the Editor", Page.Markup => "Mark up", Page.Setup => "setup", _ => page.ToString() };
        return new GuidePlace(section is null ? $"Open {name}" : $"Open {SettingsPath}{section}", page, section);
    }

    /// <summary>The user's own shortcut where the guide names one of ClipForge's defaults.</summary>
    public string CurrentShortcut(string text) => GuideKeys.Current(text, _services.Settings.Hotkeys);
}
