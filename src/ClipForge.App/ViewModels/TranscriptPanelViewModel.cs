using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using ClipForge.App.Services;
using ClipForge.Core.Editing;
using ClipForge.Core.Library;
using ClipForge.Core.Transcription;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>A line of a transcript; clicking it seeks the player.</summary>
public sealed record TranscriptLine(double Seconds, string Time, string Text, bool IsMatch);

/// <summary>
/// The Transcript section of the Library details pane for the selected
/// clip or session recording: set-up hint, Transcribe with progress and
/// Stop, then the time-stamped lines with Copy text / Save as .srt /
/// Transcribe again / Delete. Everything is labelled as coming from
/// transcription, never mixed into the user's own notes.
/// </summary>
public sealed partial class TranscriptPanelViewModel : ObservableObject
{
    private readonly AppServices _services;
    private TranscriptionService Service => _services.Transcription;
    private ClipRecord? _clip;
    private TranscriptRecord? _transcript;
    private string _highlight = "";

    public ObservableCollection<TranscriptLine> Lines { get; } = [];

    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private bool _hasTranscript;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _canTranscribe;
    [ObservableProperty] private string _hint = "";
    [ObservableProperty] private bool _showSetupButton;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _footer = "";

    /// <summary>Asks the page to seek the player to a time (seconds).</summary>
    public event Action<double>? SeekRequested;

    /// <summary>"Set up transcription": the main window opens Settings.</summary>
    public event Action? SettingsRequested;

    public TranscriptPanelViewModel(AppServices services)
    {
        _services = services;
        Service.Changed += () => Formatting.OnUi(UpdateState);
        services.SettingsChanged += () => Formatting.OnUi(UpdateState);
    }

    /// <summary>Shows the panel for <paramref name="clip"/>; <paramref name="search"/> marks matching lines.</summary>
    public void Show(ClipRecord? clip, string search)
    {
        var sameClip = clip?.Id == _clip?.Id;
        _clip = clip;
        _highlight = search?.Trim() ?? "";
        IsVisible = clip is { Kind: not ClipKind.Screenshot };
        if (!sameClip)
            Status = "";
        _transcript = IsVisible ? Service.Transcripts.Get(clip!.Id) : null;
        FillLines();
        UpdateState();
    }

    private void FillLines()
    {
        Lines.Clear();
        HasTranscript = _transcript is not null;
        if (_transcript is null)
        {
            Footer = "";
            return;
        }
        foreach (var segment in _transcript.Segments)
        {
            var seconds = segment.StartMs / 1000.0;
            var match = _highlight.Length > 0 && segment.Text.Contains(_highlight, StringComparison.OrdinalIgnoreCase);
            Lines.Add(new TranscriptLine(seconds, seconds < 1 ? "0:00" : Formatting.Duration(seconds), segment.Text, match));
        }
        var model = WhisperModels.Find(_transcript.ModelId)?.Name ?? _transcript.ModelId;
        var language = _transcript.Language.Length > 0 ? $", {LanguageName(_transcript.Language)}" : "";
        Footer = (_transcript.Segments.Count == 0 ? "No speech was found. " : "")
            + $"Transcribed on this PC with Whisper {model}{language}, {Formatting.When(_transcript.CreatedUtc)}.";
    }

    private static string LanguageName(string code) =>
        Core.Settings.TranscriptionSettings.Languages.FirstOrDefault(l => l.Code == code).Name ?? code;

    private void UpdateState()
    {
        var runningHere = _clip is not null && Service.CurrentClipId == _clip.Id;
        IsRunning = runningHere;
        Progress = runningHere ? Service.CurrentProgress : 0;
        if (runningHere)
            Status = $"Transcribing… {Service.CurrentProgress:0%}";
        var blocker = Service.Blocker;
        ShowSetupButton = blocker is not null && Service.IsAvailable;
        Hint = blocker ?? (Service.CurrentClipId is not null && !runningHere ? "Another clip is being transcribed." : "");
        CanTranscribe = IsVisible && blocker is null && Service.CurrentClipId is null && _clip is { Status: not ClipStatus.Missing };
    }

    [RelayCommand]
    private async Task Transcribe()
    {
        if (_clip is not { } clip || !CanTranscribe)
            return;
        Status = "Getting ready…";
        try
        {
            var record = await Service.TranscribeAsync(clip);
            if (_clip?.Id == clip.Id)
            {
                _transcript = record;
                FillLines();
                Status = record.Segments.Count == 0 ? "Done. No speech was found." : "";
            }
        }
        catch (OperationCanceledException)
        {
            if (_clip?.Id == clip.Id)
                Status = "Transcription stopped.";
        }
        catch (ModelException ex)
        {
            if (_clip?.Id == clip.Id)
                Status = ex.Message;
        }
        catch (IOException ex)
        {
            if (_clip?.Id == clip.Id)
                Status = "Couldn't transcribe: " + ex.Message;
        }
        UpdateState();
    }

    [RelayCommand]
    private void Stop() => Service.CancelTranscription();

    [RelayCommand]
    private void Seek(TranscriptLine? line)
    {
        if (line is not null)
            SeekRequested?.Invoke(line.Seconds);
    }

    [RelayCommand]
    private void CopyText()
    {
        if (_transcript is null)
            return;
        Clipboard.SetText(WhisperOutput.ToPlainText(_transcript.Segments));
        Status = "Copied.";
    }

    /// <summary>
    /// Saves the transcript as SubRip captions next to the clip (or wherever
    /// the user picks). The Editor's caption import reads the same format.
    /// </summary>
    [RelayCommand]
    private void SaveSrt()
    {
        if (_transcript is null || _clip is null)
            return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save the transcript as captions",
            Filter = "Captions (*.srt)|*.srt",
            FileName = Path.GetFileNameWithoutExtension(_clip.FilePath) + ".srt",
            InitialDirectory = Path.GetDirectoryName(_clip.FilePath),
        };
        if (dialog.ShowDialog() != true)
            return;
        var cues = _transcript.Segments.Select((s, i) => new CaptionCue
        {
            Id = $"t{i}",
            Start = s.StartMs * (Ticks.PerSecond / 1000),
            Duration = Math.Max(1, s.EndMs - s.StartMs) * (Ticks.PerSecond / 1000),
            Text = s.Text,
        });
        try
        {
            File.WriteAllText(dialog.FileName, Srt.Write(cues));
            Status = "Saved. You can add it as captions in the Editor.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = "Couldn't save: " + ex.Message;
        }
    }

    [RelayCommand]
    private void Delete()
    {
        if (_clip is null || _transcript is null)
            return;
        Service.Transcripts.Delete(_clip.Id);
        _transcript = null;
        FillLines();
        Status = "Transcript deleted.";
        UpdateState();
    }

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke();
}
