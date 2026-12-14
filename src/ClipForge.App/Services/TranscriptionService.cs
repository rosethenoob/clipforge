using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using ClipForge.Core.Transcription;
using ClipForge.Data;

namespace ClipForge.App.Services;

/// <summary>
/// Optional local transcription: model downloads (only when the user asks)
/// and one transcription job at a time. Lives for the whole app run so a
/// download or job keeps going while the user moves between pages.
///
/// THREADING: <see cref="Changed"/> fires from worker threads (download and
/// whisper progress); view models marshal to the UI with Formatting.OnUi.
/// </summary>
public sealed class TranscriptionService
{
    private readonly AppServices _services;
    private readonly WhisperRunner? _runner;
    private readonly ConcurrentDictionary<string, (double Fraction, CancellationTokenSource Cancel)> _downloads = new();
    private HttpClient? _http; // created on the first download; never touched otherwise
    private CancellationTokenSource? _job;

    public ModelStore Models { get; }
    public TranscriptRepository Transcripts { get; }

    /// <summary>whisper-cli.exe and ffmpeg are both present.</summary>
    public bool IsAvailable => _runner is not null;

    /// <summary>Id of the Library item being transcribed, or null.</summary>
    public string? CurrentClipId { get; private set; }
    public double CurrentProgress { get; private set; }

    /// <summary>Any download or job progress or state change.</summary>
    public event Action? Changed;

    public TranscriptionService(AppServices services)
    {
        _services = services;
        Models = new ModelStore(services.Paths.WhisperModelsDirectory);
        Transcripts = new TranscriptRepository(services.Database);
        if (services.Media is { } media && WhisperRunner.Locate(AppContext.BaseDirectory) is { } cli)
            _runner = new WhisperRunner(cli, media);
    }

    /// <summary>The model chosen in Settings, if it's actually on this PC.</summary>
    public WhisperModel? ReadyModel =>
        WhisperModels.Find(_services.Settings.Transcription.ModelId) is { } model && Models.IsInstalled(model) ? model : null;

    /// <summary>Why Transcribe can't run right now, in words for the user; null when it can.</summary>
    public string? Blocker
    {
        get
        {
            var settings = _services.Settings.Transcription;
            if (!IsAvailable)
                return "Transcription isn't included in this copy of ClipForge.";
            if (!settings.Enabled)
                return "Transcription is off. You can turn it on in Settings.";
            if (WhisperModels.Find(settings.ModelId) is not { } model)
                return "Choose a model in Settings first.";
            if (!Models.IsInstalled(model))
                return $"The {model.Name} model isn't on this PC yet. Get it in Settings.";
            return null;
        }
    }

    // ---- Downloads ----------------------------------------------------------

    public bool IsDownloading(WhisperModel model) => _downloads.ContainsKey(model.Id);
    public double DownloadProgress(WhisperModel model) => _downloads.TryGetValue(model.Id, out var d) ? d.Fraction : 0;

    /// <summary>
    /// Downloads a model from Hugging Face. The caller has already shown the
    /// user the source and size and got a yes; nothing calls this otherwise.
    /// </summary>
    public async Task DownloadAsync(WhisperModel model)
    {
        var cancel = new CancellationTokenSource();
        if (!_downloads.TryAdd(model.Id, (0, cancel)))
            return;
        Changed?.Invoke();
        try
        {
            _http ??= CreateHttpClient();
            var progress = new Progress<double>(fraction =>
            {
                _downloads[model.Id] = (fraction, cancel);
                Changed?.Invoke();
            });
            await new ModelDownloader(_http, Models).DownloadAsync(model, progress, cancel.Token);
        }
        finally
        {
            _downloads.TryRemove(model.Id, out _);
            cancel.Dispose();
            Changed?.Invoke();
        }
    }

    public void CancelDownload(WhisperModel model)
    {
        if (_downloads.TryGetValue(model.Id, out var download))
            download.Cancel.Cancel();
    }

    // A generic client name: no user, machine or app-install details go to Hugging Face.
    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan }; // multi-GB files; cancel is by token
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ClipForge/1.0");
        return client;
    }

    // ---- Transcribing -------------------------------------------------------

    /// <summary>
    /// Transcribes one Library item with the chosen model, language and voice
    /// source, and saves the result (replacing an earlier transcript).
    /// Throws <see cref="ModelException"/> with user-facing text.
    /// </summary>
    public async Task<TranscriptRecord> TranscribeAsync(ClipRecord clip)
    {
        if (Blocker is { } reason)
            throw new ModelException(reason);
        if (CurrentClipId is not null)
            throw new ModelException("Another clip is being transcribed. Wait for it to finish or stop it first.");
        var model = ReadyModel!;
        var settings = _services.Settings.Transcription;
        var job = _job = new CancellationTokenSource();
        CurrentClipId = clip.Id;
        CurrentProgress = 0;
        Changed?.Invoke();
        try
        {
            var progress = new Progress<double>(fraction =>
            {
                CurrentProgress = fraction;
                Changed?.Invoke();
            });
            var track = WhisperRunner.TrackFor(settings.Source, clip.AudioTracks);
            var (language, segments) = await _runner!.TranscribeAsync(
                clip.FilePath, track, Models.PathFor(model), settings.Language, progress, job.Token);
            var record = new TranscriptRecord(clip.Id, model.Id, language, settings.Source, DateTime.UtcNow, segments);
            Transcripts.Save(record);
            return record;
        }
        finally
        {
            _job = null;
            job.Dispose();
            CurrentClipId = null;
            CurrentProgress = 0;
            Changed?.Invoke();
        }
    }

    public void CancelTranscription() => _job?.Cancel();

    /// <summary>A model was added or deleted outside a download (import, delete).</summary>
    public void NotifyModelsChanged() => Changed?.Invoke();

    /// <summary>Stops anything running (app shutdown).</summary>
    public void CancelAll()
    {
        CancelTranscription();
        foreach (var download in _downloads.Values)
            download.Cancel.Cancel();
    }
}
