using System.Threading.Tasks;
using System.Windows.Threading;
using ClipForge.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

public enum Page { Home, Preview, Clips, Sessions, Editor, Markup, Profiles, Settings, Diagnostics, Setup, Guide, Changelog, Credits }

/// <summary>Shell: owns the page view models and which one is showing.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private Page _currentPage = Page.Home;
    private bool _asking;
    [ObservableProperty] private object _currentView;

    public HomeViewModel Home { get; }
    public LibraryViewModel Library { get; }
    public SessionsViewModel Sessions { get; }
    public EditorViewModel Editor { get; }
    public MarkupViewModel Markup { get; }
    public PreviewViewModel Preview { get; }
    public ProfilesViewModel Profiles { get; }
    public SetupViewModel Setup { get; }
    public SettingsViewModel Settings { get; }
    /// <summary>The help center (F1).</summary>
    public GuideViewModel Guide { get; }
    public DiagnosticsViewModel Diagnostics { get; }
    public CreditsViewModel Credits { get; } = new();
    /// <summary>What's new in each version.</summary>
    public ChangelogViewModel Changelog { get; }

    public MainViewModel(AppServices services, ClipActions actions)
    {
        Home = new HomeViewModel(services, actions);
        Library = new LibraryViewModel(services);
        Sessions = new SessionsViewModel(services, actions);
        Editor = new EditorViewModel(services);
        Markup = new MarkupViewModel(services);
        Preview = new PreviewViewModel(services);
        Profiles = new ProfilesViewModel(services);
        Settings = new SettingsViewModel(services);
        Setup = new SetupViewModel(services, Settings.Updates);
        Diagnostics = new DiagnosticsViewModel(services);
        Guide = new GuideViewModel(services);
        Changelog = new ChangelogViewModel(services.Updates);
        Settings.Updates.NotesRequested += () =>
        {
            Changelog.Refresh(); // the page may be open already, from before there was an update
            CurrentPage = Page.Changelog;
        };
        Guide.PlaceRequested += (page, section) =>
        {
            Settings.OpenAt = section;
            CurrentPage = page;
        };
        _currentView = Home;
        Home.LibraryRequested += () => CurrentPage = Page.Clips;
        Home.ShowInLibraryRequested += path =>
        {
            CurrentPage = Page.Clips;
            _ = Library.ShowAsync(path);
        };
        Home.ProfilesRequested += () => CurrentPage = Page.Profiles;
        Settings.SetupRequested += () => CurrentPage = Page.Setup;
        Setup.Closed += () => CurrentPage = Page.Home;
        Library.EditRequested += clip =>
        {
            Editor.Load(clip);
            CurrentPage = Page.Editor;
        };
        Library.Transcript.SettingsRequested += () =>
        {
            Settings.OpenAt = "Transcription";
            CurrentPage = Page.Settings;
        };
        Sessions.ShowInLibraryRequested += path =>
        {
            CurrentPage = Page.Clips;
            _ = Library.ShowAsync(path);
        };
        Profiles.InputOverlaysRequested += profileId =>
        {
            CurrentPage = Page.Preview; // opens with the overlays in use, so pick the profile after that
            Preview.ShowPlugins = true;
            Preview.Overlays.Edit(profileId);
        };
        Library.MarkupRequested += async screenshot =>
        {
            if (await Markup.OpenAsync(screenshot))
                CurrentPage = Page.Markup;
        };
        Library.MontageRequested += clips =>
        {
            Editor.LoadClips(clips);
            CurrentPage = Page.Editor;
        };
    }

    /// <summary>
    /// The page on screen. Setting it asks first if the page being left has unsaved changes, so the value may not
    /// change until that's answered, or at all. Code that goes on with the new page must clear the old one itself.
    /// </summary>
    public Page CurrentPage
    {
        get => _currentPage;
        set
        {
            if (value == _currentPage || _asking)
                return;
            // Mark up is left out: it keeps the open picture and its marks for when you come back.
            if (CurrentView is not MarkupViewModel && CurrentView is IUnsavedChanges { HasUnsavedChanges: true } page)
                _ = AskAndGoAsync(page, value);
            else
                Show(value);
        }
    }

    private async Task AskAndGoAsync(IUnsavedChanges page, Page next)
    {
        _asking = true;
        try
        {
            // The menu is in the middle of selecting the other page. Let it finish, then put its selection back.
            await Dispatcher.Yield();
            OnPropertyChanged(nameof(CurrentPage));
            if (!await UnsavedChanges.MayLeaveAsync(page))
                return;
        }
        finally
        {
            _asking = false;
        }
        Show(next);
    }

    /// <summary>Asks about the unsaved changes of every page before ClipForge quits. False = don't quit.</summary>
    public async Task<bool> MayQuitAsync()
    {
        foreach (var (number, page) in new (Page, IUnsavedChanges)[] { (Page.Profiles, Profiles), (Page.Settings, Settings), (Page.Markup, Markup) })
        {
            if (!page.HasUnsavedChanges)
                continue;
            if (!await UnsavedChanges.MayLeaveAsync(page))
            {
                CurrentPage = number; // to what still needs saving
                return false;
            }
        }
        return !Editor.IsExporting || Dialogs.Confirm("Quit and stop the export?", "An export is still running. If you quit now, you'll have to start it again. Your edit is saved.",
            "Quit", destructive: true, cancel: "Keep exporting");
    }

    [RelayCommand]
    private void Navigate(Page page) => CurrentPage = page;

    [RelayCommand]
    private void Help()
    {
        Guide.OpenFor(CurrentPage); // from Help itself this goes to the list of topics
        CurrentPage = Page.Guide;
    }

    private void Show(Page value)
    {
        _currentPage = value;
        OnPropertyChanged(nameof(CurrentPage));
        CurrentView = value switch
        {
            Page.Preview => Preview,
            Page.Clips => Library,
            Page.Sessions => Sessions,
            Page.Editor => Editor,
            Page.Markup => Markup,
            Page.Profiles => Profiles,
            Page.Setup => Setup,
            Page.Settings => Settings,
            Page.Diagnostics => Diagnostics,
            Page.Guide => Guide,
            Page.Changelog => Changelog,
            Page.Credits => Credits,
            _ => Home,
        };
        Preview.SetActive(value == Page.Preview);
        if (value != Page.Editor)
            Editor.Leave();
        if (value == Page.Changelog)
            Changelog.Refresh();
        if (value == Page.Diagnostics)
            Diagnostics.Refresh();
        if (value == Page.Editor)
            Editor.RefreshRecent();
        if (value == Page.Markup)
            Markup.RefreshRecent();
        if (value == Page.Sessions)
            Sessions.Refresh();
        else
            Sessions.StopPreview();
        if (value == Page.Setup)
            _ = Setup.OpenAsync();
    }
}
