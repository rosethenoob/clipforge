using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.App.ViewModels;
using ClipForge.Core.Settings;
using ClipForge.Core.Updates;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipForge.App.Services;

/// <summary>
/// Finds new versions of ClipForge on GitHub and gets them ready to install.
/// </summary>
/// <remarks>
/// NETWORK: besides transcription models this is the only thing that goes online, and only to GitHub. Once a day it reads
/// one small file there. The request says "ClipForge" and nothing about the user, the PC or the installed version.
/// Downloads start when the user asks, or by themselves if they chose that. With checks turned off, nothing here runs.
///
/// A problem the user didn't ask about stays in the log if it passes by itself, like being offline.
///
/// THREADING: call it from the UI thread; its properties change there.
/// </remarks>
public sealed partial class UpdateService : ObservableObject
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    public static UpdateFeed Feed { get; } = new(typeof(UpdateService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "UpdateFeed").Value!);
    public static string PublicKey { get; } = ReadPublicKey();

    private readonly AppServices _services;
    private readonly UpdateStateStore _store;
    private readonly UpdateTarget _target;
    private readonly Lazy<UpdateClient> _client;
    private UpdateState _state;
    private DateTime? _lastFailureUtc;
    private CancellationTokenSource? _cancel;
    private Task _download = Task.CompletedTask;
    private bool _downloadsByItself;
    private bool _isCleanedUp;

    [ObservableProperty] private UpdateStage _stage;
    /// <summary>The newer version, or null.</summary>
    [ObservableProperty] private UpdateManifest? _update;
    /// <summary>0 to 1, while downloading.</summary>
    [ObservableProperty] private double _progress;
    /// <summary>Downloaded completely; being checked and unpacked, which can't be measured.</summary>
    [ObservableProperty] private bool _isPreparing;
    [ObservableProperty] private bool _isChecking;
    /// <summary>Why the stage is Failed, in words for the user.</summary>
    [ObservableProperty] private string _problem = "";

    public UpdateService(AppServices services)
    {
        _services = services;
        _store = new UpdateStateStore(services.Paths.UpdateDirectory);
        _state = _store.Load();
        _target = UpdateTarget.Find();
        _client = new Lazy<UpdateClient>(() => new UpdateClient(CreateHttpClient(), Feed, PublicKey, services.Paths.UpdateDirectory));
        NoteLastAttempt();
        ReadRelease();
        services.SettingsChanged += Refresh;
        services.Engine.StateChanged += () => Formatting.OnUi(StopIfBusy);
    }

    public static Version RunningVersion => UpdateTarget.RunningVersion;
    public DateTime? LastCheckUtc => _state.LastCheckUtc;
    /// <summary>ClipForge can install updates itself. Otherwise the user gets them from the download page.</summary>
    public bool CanInstall => _target.CanUpdate;
    /// <summary>A build from the source code. It may be newer than any release, so it doesn't look for one by itself.</summary>
    public bool IsDevelopmentBuild => !AdministratorSetup.IsProtectedCopy && !AdministratorSetup.IsCompletePackage(_target.Folder);
    /// <summary>Set if this is the first start after an update.</summary>
    public Version? JustUpdatedTo { get; private set; }
    /// <summary>A game is being captured, or something is being saved. A download would take bandwidth and disk time from it.</summary>
    public bool IsBusy => _services.Engine.CaptureTarget?.Kind == "game" || _services.Engine.RecordingActive || _services.Replay?.Pending > 0;

    // ---- By itself ---------------------------------------------------------

    /// <summary>Called a while after ClipForge starts, then every minute.</summary>
    public async Task TickAsync()
    {
        CleanUp();
        // The first setup says that ClipForge checks and lets you turn it off, so nothing happens before that.
        if (IsDevelopmentBuild || !_services.GlobalSettings.General.FirstRunCompleted)
            return;
        var mode = _services.GlobalSettings.Updates.Mode;
        if (!IsChecking && Stage != UpdateStage.Downloading && UpdatePolicy.IsCheckDue(mode, _state.LastCheckUtc, _lastFailureUtc, DateTime.UtcNow))
            await CheckAsync(byItself: true);
        if (CanInstall && UpdatePolicy.MayDownloadByItself(_services.GlobalSettings.Updates.Mode, Stage, IsBusy, _lastFailureUtc, DateTime.UtcNow))
            await StartDownload(byItself: true);
    }

    private void StopIfBusy()
    {
        if (_downloadsByItself && IsBusy)
            _cancel?.Cancel(); // goes on from here once the game has closed
    }

    // ---- Asked for ---------------------------------------------------------

    /// <summary>Looks for a new version now.</summary>
    /// <exception cref="UpdateException">It couldn't; the message is for the user.</exception>
    public Task CheckNowAsync() => CheckAsync(byItself: false);

    /// <summary>Downloads the update. It then installs at the next start, whatever the setting says.</summary>
    public Task GetAsync()
    {
        if (Update is not { } update || Stage == UpdateStage.Downloading)
            return Task.CompletedTask;
        Problem = "";
        if (UpdatePolicy.HasFailed(_state, update.Version))
            Remember(_state with { AttemptedVersion = "", FailedVersion = update.VersionText }); // trying again is the user's call, and this is it
        return StartDownload(byItself: false);
    }

    public void StopDownload() => _cancel?.Cancel();

    /// <summary>The user doesn't want the downloaded update after all.</summary>
    public void CancelInstall()
    {
        Remember(_state with { ReadyVersion = "", AskedFor = false });
        _isCleanedUp = false;
        Refresh();
    }

    /// <summary>Starts the installation. The last thing ClipForge does before its process ends.</summary>
    public bool Install() => Update is { } update && UpdateInstaller.Start(_services.Paths, _store, _state, update, _target, hidden: false);

    // ---- Checking ----------------------------------------------------------

    private async Task CheckAsync(bool byItself)
    {
        if (IsChecking)
            return;
        IsChecking = true;
        try
        {
            var release = await _client.Value.CheckAsync(CancellationToken.None);
            _lastFailureUtc = null;
            Remember(_state with { LastCheckUtc = DateTime.UtcNow, Release = release });
            ReadRelease();
        }
        catch (UpdateException ex)
        {
            _services.Log("Update check failed: " + ex.Message);
            if (!byItself)
                throw;
            _lastFailureUtc = DateTime.UtcNow;
        }
        finally
        {
            IsChecking = false;
            OnPropertyChanged(nameof(LastCheckUtc));
        }
    }

    private void ReadRelease()
    {
        UpdateManifest? update = null;
        try
        {
            update = _state.Release.Length > 0 ? UpdateManifest.Read(_state.Release, PublicKey) : null;
        }
        catch (UpdateException ex)
        {
            _services.Log("The saved update information can't be used: " + ex.Message);
        }
        if (update?.Version != Update?.Version)
            Problem = ""; // it was about another version
        Update = update?.Version > RunningVersion ? update : null;
        Refresh();
    }

    /// <summary>Works out the stage from what's known. Everything that changes one of those things ends here.</summary>
    private void Refresh() => Stage = Update switch
    {
        null => UpdateStage.None,
        _ when _cancel is not null => UpdateStage.Downloading,
        { } update when _target.Version >= update.Version => UpdateStage.RestartOnly,
        _ when Problem.Length > 0 => UpdateStage.Failed,
        { } update when UpdatePolicy.MayInstall(_services.GlobalSettings.Updates.Mode, _state, update.Version) => UpdateStage.Ready,
        { } update when UpdatePolicy.HasFailed(_state, update.Version) => UpdateStage.Failed,
        _ => UpdateStage.Available,
    };

    // ---- Downloading -------------------------------------------------------

    private Task StartDownload(bool byItself) => _download = DownloadAsync(byItself);

    private async Task DownloadAsync(bool byItself)
    {
        if (Update is not { } update || _cancel is not null || !CanInstall)
            return;
        using var cancel = _cancel = new CancellationTokenSource();
        _downloadsByItself = byItself;
        Progress = 0;
        Refresh();
        try
        {
            if (_state.ReadyVersion != update.VersionText)
                await PrepareAsync(update, cancel.Token);
            Remember(_state with { ReadyVersion = update.VersionText, AskedFor = _state.AskedFor || !byItself });
            _lastFailureUtc = null;
        }
        catch (OperationCanceledException)
        {
            // Stopped. What has arrived stays, and the next try goes on from there.
        }
        catch (UpdateException ex)
        {
            _lastFailureUtc = DateTime.UtcNow;
            _services.Log($"Downloading ClipForge {update.VersionText} failed: {ex}");
            if (!byItself || !ex.IsConnection)
                Problem = ex.Message;
        }
        finally
        {
            _cancel = null;
            IsPreparing = false;
            Refresh();
        }
    }

    private async Task PrepareAsync(UpdateManifest update, CancellationToken cancellationToken)
    {
        var progress = new Progress<double>(p =>
        {
            Progress = p;
            IsPreparing = p >= 1; // what follows is checking and unpacking
        });
        if (_state.FailedVersion != update.VersionText
            && await Task.Run(() => _client.Value.PrepareChangesAsync(update, _target.Folder, progress, cancellationToken), cancellationToken))
            return;

        _services.Log($"Downloading all of ClipForge {update.VersionText}, not just what changed.");
        Progress = 0;
        IsPreparing = false;
        var path = await Task.Run(() => _client.Value.DownloadAsync(update, update.Portable, progress, cancellationToken), cancellationToken);
        IsPreparing = true;
        try
        {
            await Task.Run(() => FolderUpdate.Unpack(path, _target.Folder, update.VersionText), cancellationToken);
            File.Delete(path); // everything in it is unpacked now
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new UpdateException("Couldn't unpack the update: " + ex.Message, ex);
        }
    }

    // ---- Remembering and cleaning up ---------------------------------------

    private void NoteLastAttempt()
    {
        if (_state.AttemptedVersion.Length == 0 || !Version.TryParse(_state.AttemptedVersion, out var attempted) || attempted > RunningVersion)
            return;
        // An administrator copy stays old until it's updated too, and its version says nothing about the attempt.
        JustUpdatedTo = RunningVersion;
        Remember(_state with { AttemptedVersion = "", FailedVersion = "" });
        _services.Clips.LogActivity("update", $"ClipForge was updated to {RunningVersion}.");
    }

    private void Remember(UpdateState state)
    {
        _state = state;
        try
        {
            _store.Save(state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _services.Log("Couldn't save the update state: " + ex.Message);
        }
    }

    /// <summary>
    /// Deletes downloads that aren't needed anymore. Not at startup: the program that did an update may still be running
    /// from one of them. Files in use are left for the next call.
    /// </summary>
    private void CleanUp()
    {
        if (_isCleanedUp || _cancel is not null)
            return;
        var keep = Update is { } update ? new[] { update.Portable.Name } : [];
        var isUnpacked = Update is { } next && _state.ReadyVersion == next.VersionText;
        try
        {
            if (Directory.Exists(_services.Paths.UpdateDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(_services.Paths.UpdateDirectory, "ClipForge-*").Where(f => !keep.Any(k => Path.GetFileName(f).StartsWith(k, StringComparison.OrdinalIgnoreCase))))
                    File.Delete(file);
            }
            if (CanInstall && !isUnpacked)
                FolderUpdate.CleanUp(_target.Folder);
            _isCleanedUp = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still in use. The next minute tries again.
        }
    }

    public async Task ShutDownAsync()
    {
        _cancel?.Cancel();
        await Task.WhenAny(_download, Task.Delay(StopTimeout));
    }

    private static string ReadPublicKey()
    {
        using var reader = new StreamReader(typeof(UpdateService).Assembly.GetManifestResourceStream("ClipForge.UpdateKey.pem")!);
        return reader.ReadToEnd();
    }

    private static HttpClient CreateHttpClient()
    {
        // The client limits the time of a check itself, and a download may take as long as it keeps going.
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ClipForge");
        return client;
    }

#if UI_CHECKS
    /// <summary>Shows a stage without a download, for the pictures of a UI check.</summary>
    internal void Pretend(UpdateStage stage, Version version, double progress = 0, string problem = "")
    {
        Update = new UpdateManifest(version, new UpdateFile("", 0, ""), $"## {version} (2027-01-05)\n\n### New\n\n- Something from a **newer** version.\n");
        Progress = progress;
        Problem = problem;
        Stage = stage;
    }
#endif
}
