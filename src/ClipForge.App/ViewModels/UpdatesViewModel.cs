using System;
using System.IO;
using System.Threading.Tasks;
using ClipForge.App.Services;
using ClipForge.Core.Settings;
using ClipForge.Core.Updates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>
/// The bar at the top of the window and Settings > Updates. Both show the same state and have the same buttons.
/// </summary>
/// <remarks>Choices here are saved right away. The bar's "Don't show again" changes one of them from any page, and a Save button further down would write the old value back.</remarks>
public sealed partial class UpdatesViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly UpdateService _updates;
    private Version? _closedVersion;

    /// <summary>The result of Check now.</summary>
    [ObservableProperty] private string _checkResult = "";

    /// <summary>The user wants to restart into the update.</summary>
    public event Action? RestartRequested;

    /// <summary>The user wants to read what's new. The page in the app has it, also without a connection.</summary>
    public event Action? NotesRequested;

    public UpdatesViewModel(AppServices services)
    {
        _services = services;
        _updates = services.Updates;
        _updates.PropertyChanged += (_, _) => OnPropertyChanged(string.Empty); // nearly everything below depends on it
        services.SettingsChanged += () => OnPropertyChanged(string.Empty);
        // Whether a download waits depends on the game.
        services.Engine.StateChanged += () => Formatting.OnUi(() => OnPropertyChanged(nameof(StatusText)));
    }

    private UpdateSettings Settings => _services.GlobalSettings.Updates;
    private UpdateStage Stage => _updates.Stage;
    private string NewVersion => _updates.Update?.VersionText ?? "";
    private static string Running => UpdateService.RunningVersion.ToString(3);

    // ---- What it says ------------------------------------------------------

    public bool ShowBanner => UpdatePolicy.ShowBanner(Settings, Stage, _updates.CanInstall, _updates.Update?.Version, _closedVersion);

    public string Text => Stage switch
    {
        UpdateStage.Available => $"ClipForge {NewVersion} is out. You have {Running}.",
        UpdateStage.Downloading when _updates.IsPreparing => $"Getting ClipForge {NewVersion} ready…",
        UpdateStage.Downloading => $"Downloading ClipForge {NewVersion}… {_updates.Progress:P0}",
        UpdateStage.Ready => $"ClipForge {NewVersion} is ready. It installs the next time ClipForge starts.",
        UpdateStage.RestartOnly => $"ClipForge {NewVersion} is installed. Restart ClipForge to use it.",
        UpdateStage.Failed when _updates.Problem.Length > 0 => _updates.Problem,
        UpdateStage.Failed => $"ClipForge {NewVersion} didn't install, so you still have {Running}.",
        _ => "",
    };

    /// <summary>The same for Settings, which also has something to say when there's no update.</summary>
    public string StatusText => Stage switch
    {
        UpdateStage.None => _updates.IsChecking ? "Checking…" : _updates.LastCheckUtc is null ? "ClipForge hasn't checked for updates yet." : "You have the newest version.",
        UpdateStage.Available when Settings.Mode == UpdateMode.Automatic && _updates.CanInstall && _updates.IsBusy => Text + " It downloads once you're done playing or recording.",
        UpdateStage.Available when !_updates.CanInstall => Text + " " + WhyNot,
        _ => Text,
    };

    private string WhyNot => _updates.IsDevelopmentBuild
        ? "This copy was built from the source code, so it can't update itself."
        : "ClipForge can't change the folder it's in, so download the new version yourself.";

    public string VersionText { get; } = $"Version {Running}";
    public string LastCheckText => _updates.LastCheckUtc is { } last ? "Last check: " + Formatting.When(last) : "";
    public bool IsWarning => Stage is UpdateStage.Available or UpdateStage.Failed;
    public bool IsDownloading => Stage == UpdateStage.Downloading;
    public bool IsIndeterminate => _updates.IsPreparing;
    public double Progress => _updates.Progress;

    /// <summary>The main button, or "" for none.</summary>
    public string ActionText => Stage switch
    {
        UpdateStage.Available => _updates.CanInstall ? "Update now" : "Open download page",
        UpdateStage.Ready => "Restart and update",
        UpdateStage.RestartOnly => "Restart",
        UpdateStage.Failed => "Try again",
        _ => "",
    };

    public bool HasNotes => Stage is UpdateStage.Available or UpdateStage.Ready or UpdateStage.RestartOnly;
    public bool HasFailed => Stage == UpdateStage.Failed;
    /// <summary>Anything else would come back by itself with automatic updates on.</summary>
    public bool CanCancelInstall => Stage == UpdateStage.Ready && Settings.Mode != UpdateMode.Automatic;
    /// <summary>Only for the notice that there's an update. The others are about one the user is in the middle of.</summary>
    public bool CanSilence => Stage == UpdateStage.Available;

    // ---- Choices -----------------------------------------------------------

    public UpdateMode Mode
    {
        get => Settings.Mode;
        set => Change(Settings with { Mode = value });
    }

    public bool ShowsBanner
    {
        get => Settings.ShowBanner;
        set => Change(Settings with { ShowBanner = value });
    }

    /// <summary>The check box in setup. On doesn't turn off automatic updates somebody chose before.</summary>
    public bool Checks
    {
        get => Mode != UpdateMode.Off;
        set
        {
            if (value != Checks)
                Mode = value ? UpdateMode.Notify : UpdateMode.Off;
        }
    }

    private void Change(UpdateSettings updates)
    {
        if (updates == Settings)
            return;
        try
        {
            _services.ChangeUpdateSettings(updates);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Tell("The setting wasn't saved", _services.Describe(ex));
        }
        OnPropertyChanged(string.Empty); // also after a failure, to put the old choice back on screen
    }

    // ---- Buttons -----------------------------------------------------------

    [RelayCommand]
    private async Task Act()
    {
        switch (Stage)
        {
            case UpdateStage.Available when !_updates.CanInstall:
                OpenDownloadPage();
                break;
            case UpdateStage.Available or UpdateStage.Failed:
                await _updates.GetAsync();
                break;
            case UpdateStage.Ready or UpdateStage.RestartOnly:
                RestartRequested?.Invoke();
                break;
        }
    }

    [RelayCommand]
    private async Task Check()
    {
        CheckResult = "";
        try
        {
            await _updates.CheckNowAsync();
            _closedVersion = null; // asking again means wanting to know
        }
        catch (UpdateException ex)
        {
            CheckResult = ex.Message;
        }
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private void Stop() => _updates.StopDownload();

    [RelayCommand]
    private void CancelInstall() => _updates.CancelInstall();

    [RelayCommand]
    private void OpenNotes() => NotesRequested?.Invoke();

    [RelayCommand]
    private static void OpenDownloadPage() => ShellOpen.Open(UpdateService.Feed.DownloadPage);

    [RelayCommand]
    private void CloseBanner()
    {
        _closedVersion = _updates.Update?.Version;
        OnPropertyChanged(nameof(ShowBanner));
    }

    [RelayCommand]
    private void Silence() => ShowsBanner = false;
}
