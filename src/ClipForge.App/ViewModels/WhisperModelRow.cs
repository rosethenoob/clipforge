using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using ClipForge.App.Services;
using ClipForge.Core.Transcription;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>
/// One Whisper model in Settings, with the three ways to get it: Download
/// (from Hugging Face, after a yes/no that names the source and size), Open
/// download page (the browser does it; ClipForge makes no request), and Add
/// a file I downloaded. These act immediately; choosing the model to USE is
/// a normal setting saved with Save (see SettingsViewModel).
/// </summary>
public sealed partial class WhisperModelRow : ObservableObject
{
    private readonly TranscriptionService _service;
    private readonly Action<WhisperModelRow> _choose;

    public WhisperModel Model { get; }
    public string Name => Model.Name;
    public string Size => Formatting.Size(Model.SizeBytes);
    public string Details => $"{Model.Summary} Needs {Model.MemoryNote}.";

    [ObservableProperty] private bool _isChosen;
    [ObservableProperty] private string _state = "";
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _error = "";

    public bool CanGet => !IsInstalled && !IsDownloading;

    public WhisperModelRow(WhisperModel model, TranscriptionService service, Action<WhisperModelRow> choose)
    {
        Model = model;
        _service = service;
        _choose = choose;
        Refresh();
    }

    /// <summary>Re-reads installed/downloading state (called on service changes, on the UI thread).</summary>
    public void Refresh()
    {
        IsInstalled = _service.Models.IsInstalled(Model);
        IsDownloading = _service.IsDownloading(Model);
        Progress = _service.DownloadProgress(Model);
        State = IsDownloading ? $"Downloading… {Progress:0%} of {Size}"
            : IsInstalled ? "On this PC"
            : _service.Models.IsUnverified(Model) ? "Found in the models folder. Check it with Add a file."
            : "Not on this PC";
        OnPropertyChanged(nameof(CanGet));
    }

    partial void OnIsChosenChanged(bool value)
    {
        if (value)
            _choose(this);
    }

    [RelayCommand]
    private async Task Download()
    {
        var details =
            $"From: {Model.DownloadUri}\nTo: {_service.Models.Directory}\n\n" +
            "Only the model file is downloaded. Nothing about you or your clips is sent, and after this, transcription works offline.";
        if (!Dialogs.Confirm($"Download the {Name} model ({Size}) from Hugging Face?", details, "Download"))
            return;
        Error = "";
        try
        {
            await _service.DownloadAsync(Model);
        }
        catch (OperationCanceledException)
        {
            Error = "Download stopped. Download again to pick up where it left off.";
        }
        catch (ModelException ex)
        {
            Error = ex.Message;
        }
        Refresh();
    }

    [RelayCommand]
    private void CancelDownload() => _service.CancelDownload(Model);

    [RelayCommand]
    private void OpenPage()
    {
        // The browser fetches the page; ClipForge itself sends nothing.
        ShellOpen.Open($"{WhisperModels.RepositoryUrl}/blob/main/{Model.FileName}");
    }

    [RelayCommand]
    private async Task Import()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Choose the {Name} model file ({Model.FileName})",
            Filter = "Whisper model (ggml-*.bin)|ggml-*.bin|All files|*.*",
            FileName = Model.FileName,
        };
        if (dialog.ShowDialog() != true)
            return;
        Error = "";
        State = "Checking the file…";
        try
        {
            var imported = await Task.Run(() => _service.Models.ImportAsync(dialog.FileName));
            if (imported.Id != Model.Id)
                Error = $"That was the {imported.Name} model, so it was added as {imported.Name}.";
        }
        catch (ModelException ex)
        {
            Error = ex.Message;
        }
        catch (IOException ex)
        {
            Error = "Couldn't copy the file: " + ex.Message;
        }
        _service.NotifyModelsChanged();
        Refresh();
    }

    [RelayCommand]
    private void Delete()
    {
        if (!Dialogs.Confirm($"Delete the {Name} model?", $"This frees {Size} on this PC. Transcripts you already made stay.", "Delete model", destructive: true))
            return;
        _service.Models.Delete(Model);
        _service.NotifyModelsChanged();
        Refresh();
    }
}
