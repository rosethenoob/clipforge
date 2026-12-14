using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using ClipForge.Core.Settings;
using ClipForge.Core.Transcription;
using ClipForge.Data;

namespace ClipForge.Tests;

/// <summary>Model catalog, store, downloader (fake server), output parsing, storage and search.</summary>
public sealed class TranscriptionTests : IDisposable
{
    private readonly string _dir = TestPaths.NewTempDirectory();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- Catalog ---------------------------------------------------------------

    [Fact]
    public void Catalog_HasTheSixModels_WithPinnedHashes()
    {
        Assert.Equal(["Tiny", "Base", "Small", "Medium", "Large", "Turbo"], WhisperModels.All.Select(m => m.Name));
        Assert.Equal(6, WhisperModels.All.Select(m => m.FileName).Distinct().Count());
        Assert.Equal(6, WhisperModels.All.Select(m => m.SizeBytes).Distinct().Count()); // import matches by size first
        Assert.All(WhisperModels.All, m =>
        {
            Assert.Matches("^[0-9a-f]{64}$", m.Sha256);
            Assert.StartsWith("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-", m.DownloadUri.ToString());
        });
        Assert.Equal("turbo", WhisperModels.Find("TURBO")!.Id);
        Assert.Null(WhisperModels.Find("huge"));
    }

    // ---- Downloader ------------------------------------------------------------

    /// <summary>A made-up "model" whose bytes we control, so hashes can be computed here.</summary>
    private static (WhisperModel Model, byte[] Bytes) FakeModel(int size = 300_000)
    {
        var bytes = new byte[size];
        new Random(7).NextBytes(bytes);
        var model = new WhisperModel("fake", "Fake", "ggml-fake.bin", size, Convert.ToHexStringLower(SHA256.HashData(bytes)), "", "");
        return (model, bytes);
    }

    /// <summary>Serves <c>bytes</c>, honouring Range like Hugging Face's CDN does.</summary>
    private sealed class FakeServer(byte[] bytes) : HttpMessageHandler
    {
        public List<long?> RangeStarts { get; } = [];
        public CancellationTokenSource? CancelAfterHeaders { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var from = request.Headers.Range?.Ranges.First().From;
            RangeStarts.Add(from);
            var start = (int)(from ?? 0);
            var response = new HttpResponseMessage(from is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes, start, bytes.Length - start),
            };
            CancelAfterHeaders?.Cancel();
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task Download_ChecksTheHash_AndInstalls()
    {
        var (model, bytes) = FakeModel();
        var store = new ModelStore(_dir);
        var reports = new List<double>();
        await new ModelDownloader(new HttpClient(new FakeServer(bytes)), store).DownloadAsync(model, new Inline(reports.Add), default);
        Assert.True(store.IsInstalled(model));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(store.PathFor(model)));
        Assert.False(File.Exists(store.PartialPathFor(model)));
        Assert.Equal(1.0, reports[^1]);
    }

    [Fact]
    public async Task Download_ResumesFromThePart_WithARangeRequest()
    {
        var (model, bytes) = FakeModel();
        var store = new ModelStore(_dir);
        await File.WriteAllBytesAsync(store.PartialPathFor(model), bytes[..120_000]);
        var server = new FakeServer(bytes);
        await new ModelDownloader(new HttpClient(server), store).DownloadAsync(model, null, default);
        Assert.Equal([120_000L], server.RangeStarts);
        Assert.True(store.IsInstalled(model));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(store.PathFor(model)));
    }

    [Fact]
    public async Task Download_WrongContents_IsDeleted_NotInstalled()
    {
        var (model, bytes) = FakeModel();
        var tampered = (byte[])bytes.Clone();
        tampered[1000] ^= 0xFF;
        var store = new ModelStore(_dir);
        var error = await Assert.ThrowsAsync<ModelException>(() =>
            new ModelDownloader(new HttpClient(new FakeServer(tampered)), store).DownloadAsync(model, null, default));
        Assert.Contains("didn't check out", error.Message);
        Assert.False(store.IsInstalled(model));
        Assert.False(File.Exists(store.PartialPathFor(model)));
        Assert.False(File.Exists(store.PathFor(model)));
    }

    [Fact]
    public async Task Download_Cancelled_KeepsThePartForLater()
    {
        var (model, bytes) = FakeModel();
        var store = new ModelStore(_dir);
        using var cancel = new CancellationTokenSource();
        var server = new FakeServer(bytes) { CancelAfterHeaders = cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ModelDownloader(new HttpClient(server), store).DownloadAsync(model, null, cancel.Token));
        Assert.False(store.IsInstalled(model));
    }

    // ---- Store / import --------------------------------------------------------

    [Fact]
    public async Task Import_RejectsAFileThatIsntAModel()
    {
        var path = Path.Combine(_dir, "notes.bin");
        await File.WriteAllTextAsync(path, "not a model");
        var error = await Assert.ThrowsAsync<ModelException>(() => new ModelStore(Path.Combine(_dir, "models")).ImportAsync(path));
        Assert.Contains("isn't one of the Whisper models", error.Message);
    }

    [Fact]
    public async Task Import_RealTinyModel_IsRecognised_AndOriginalKept()
    {
        if (DevTinyModel() is not { } tiny)
            return;
        var store = new ModelStore(Path.Combine(_dir, "models"));
        var model = await store.ImportAsync(tiny);
        Assert.Equal("tiny", model.Id);
        Assert.True(store.IsInstalled(model));
        Assert.True(File.Exists(tiny));
        store.Delete(model);
        Assert.False(store.IsInstalled(model));
        Assert.False(File.Exists(store.PathFor(model)));
    }

    // ---- Output parsing --------------------------------------------------------

    private const string CliJson = """
        {
          "params": { "model": "ggml-tiny.bin", "language": "auto", "translate": false },
          "result": { "language": "en" },
          "transcription": [
            { "timestamps": { "from": "00:00:00,000", "to": "00:00:03,000" }, "offsets": { "from": 0, "to": 3000 }, "text": " Hello there." },
            { "timestamps": { "from": "00:00:03,000", "to": "00:00:05,000" }, "offsets": { "from": 3000, "to": 5000 }, "text": " [BLANK_AUDIO]" },
            { "timestamps": { "from": "00:00:05,000", "to": "00:00:08,500" }, "offsets": { "from": 5000, "to": 8500 }, "text": " We just won the round." },
            { "offsets": { "from": 8500, "to": 9000 }, "text": "  " }
          ]
        }
        """;

    [Fact]
    public void Parse_ReadsLanguageAndLines_DroppingNonSpeech()
    {
        var (language, segments) = WhisperOutput.Parse(CliJson);
        Assert.Equal("en", language);
        Assert.Equal([new(0, 3000, "Hello there."), new(5000, 8500, "We just won the round.")], segments);
        Assert.Equal("[0:00] Hello there.\r\n[0:05] We just won the round.\r\n".ReplaceLineEndings(), WhisperOutput.ToPlainText(segments).ReplaceLineEndings());
    }

    [Theory]
    [InlineData(TranscriptionSource.Microphone, 4, 2)]
    [InlineData(TranscriptionSource.Microphone, 3, 2)]
    [InlineData(TranscriptionSource.Microphone, 1, 0)]
    [InlineData(TranscriptionSource.Everything, 4, 0)]
    public void TrackFor_UsesTheMicTrack_OnlyWhenThereIsOne(TranscriptionSource source, int tracks, int expected) =>
        Assert.Equal(expected, WhisperRunner.TrackFor(source, tracks));

    // ---- Settings --------------------------------------------------------------

    [Fact]
    public void Settings_OffByDefault_AndUnknownValuesAreReset()
    {
        var defaults = new AppSettings().Transcription;
        Assert.False(defaults.Enabled);
        Assert.Equal("", defaults.ModelId);

        var odd = new AppSettings() with { Transcription = new TranscriptionSettings { ModelId = "huge", Language = "xx", Enabled = true } };
        var (validated, _) = SettingsValidator.Validate(odd);
        Assert.Equal("", validated.Transcription.ModelId);
        Assert.Equal("auto", validated.Transcription.Language);
        Assert.True(validated.Transcription.Enabled);
        Assert.Equal("turbo", SettingsValidator.Validate(odd with { Transcription = odd.Transcription with { ModelId = "Turbo" } }).Settings.Transcription.ModelId);
    }

    // ---- Storage and search ----------------------------------------------------

    private (ClipRepository Clips, TranscriptRepository Transcripts) CreateDb()
    {
        var database = new Database(Path.Combine(_dir, "library.db"));
        database.Initialize();
        return (new ClipRepository(database), new TranscriptRepository(database));
    }

    private static ClipRecord Clip(string id, string title) => new()
    {
        Id = id, FilePath = $@"C:\clips\{id}.mp4", Game = "Apex", Title = title, CreatedUtc = DateTime.UtcNow, DurationSeconds = 30,
    };

    private static TranscriptRecord Words(string id, params string[] lines) => new(id, "tiny", "en", TranscriptionSource.Microphone,
        new DateTime(2026, 12, 11, 20, 0, 0, DateTimeKind.Utc), lines.Select((l, i) => new TranscriptSegment(i * 2000, i * 2000 + 1500, l)).ToList());

    [Fact]
    public void Transcript_SavesReplacesAndReadsBack()
    {
        var (clips, transcripts) = CreateDb();
        clips.Upsert(Clip("a", "Clutch"));
        transcripts.Save(Words("a", "first try"));
        transcripts.Save(Words("a", "one left", "nice shot"));
        var back = transcripts.Get("a")!;
        Assert.Equal(["one left", "nice shot"], back.Segments.Select(s => s.Text));
        Assert.Equal("one left nice shot", back.Text);
        Assert.Equal(TranscriptionSource.Microphone, back.Source);
        Assert.Equal(new DateTime(2026, 12, 11, 20, 0, 0, DateTimeKind.Utc), back.CreatedUtc);
        Assert.Equal(["a"], transcripts.WithTranscript(["a", "b"]));
    }

    [Fact]
    public void Search_FindsWhatWasSaid_OnlyWhenAsked_AndSnippetsShowIt()
    {
        var (clips, transcripts) = CreateDb();
        clips.Upsert(Clip("a", "Clutch"));
        clips.Upsert(Clip("b", "Ace"));
        transcripts.Save(Words("a", "he is one shot behind the wall"));

        Assert.Equal(["a"], clips.Query(new ClipQuery { Search = "one shot" }).Select(c => c.Id));
        Assert.Empty(clips.Query(new ClipQuery { Search = "one shot", SearchTranscripts = false }));
        Assert.Equal(["b"], clips.Query(new ClipQuery { Search = "Ace" }).Select(c => c.Id));

        var snippets = transcripts.Snippets("ONE SHOT");
        Assert.Equal("he is one shot behind the wall", snippets["a"]);
        Assert.Empty(transcripts.Snippets(""));
    }

    [Fact]
    public void DeletingTheClip_DeletesItsTranscript()
    {
        var (clips, transcripts) = CreateDb();
        clips.Upsert(Clip("a", "Clutch"));
        transcripts.Save(Words("a", "gone soon"));
        clips.Delete("a");
        Assert.Null(transcripts.Get("a"));
        Assert.Empty(transcripts.Snippets("gone"));
    }

    // ---- Real whisper-cli (skipped without the exe or the dev Tiny model) -------

    /// <summary>Tiny, downloaded once during development; never downloaded by tests.</summary>
    private static string? DevTinyModel()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipForge-dev", "whisper-test", "ggml-tiny.bin");
        return File.Exists(path) ? path : null;
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class RealWhisperFactAttribute : FactAttribute
    {
        public RealWhisperFactAttribute() => Skip = Ffmpeg.Missing
            ?? (WhisperRunner.Locate(AppContext.BaseDirectory) is null ? "whisper-cli isn't on PATH." : null)
            ?? (DevTinyModel() is null ? "The small test model isn't installed on this PC." : null);
    }

    [RealWhisperFact]
    public async Task RealWhisper_TranscribesSpokenWords()
    {
        var media = Ffmpeg.Tools;
        var cli = WhisperRunner.Locate(AppContext.BaseDirectory)!;
        var tiny = DevTinyModel()!;

        // Windows' built-in speech synthesiser makes a known sentence; ffmpeg wraps it as a clip.
        var wav = Path.Combine(_dir, "speech.wav");
        var script = "Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
                     $"$s.SetOutputToWaveFile('{wav}'); $s.Speak('Hello. This is a transcription test. We just won the round.'); $s.Dispose()";
        using (var speak = Process.Start(new ProcessStartInfo("powershell", ["-NoProfile", "-Command", script]) { UseShellExecute = false, CreateNoWindow = true })!)
            await speak.WaitForExitAsync();
        if (!File.Exists(wav))
            return; // no speech voices installed
        var clip = Path.Combine(_dir, "clip.mp4");
        var (exit, errors) = await media.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=black:s=320x180:r=10", "-i", wav, "-shortest", "-c:v", "libx264", "-c:a", "aac", clip], default);
        Assert.True(exit == 0, errors);

        var reports = new List<double>();
        var (language, segments) = await new WhisperRunner(cli, media).TranscribeAsync(clip, 0, tiny, "auto", new Inline(reports.Add), default);
        var text = string.Join(" ", segments.Select(s => s.Text)).ToLowerInvariant();
        Assert.Equal("en", language);
        Assert.Contains("transcription test", text);
        Assert.Contains("won the round", text);
        Assert.All(segments, s => Assert.True(s.EndMs <= 10_000 && s.StartMs <= s.EndMs));
        Assert.Equal(1.0, reports[^1]);
    }

    private sealed class Inline(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
