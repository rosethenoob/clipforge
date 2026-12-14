using ClipForge.Core.Editing;
using ClipForge.Core.Library;
using ClipForge.Data;

namespace ClipForge.Tests;

/// <summary>An edit becoming a file in Exports and an entry in the Library.</summary>
public class EditExporterTests
{
    private sealed class World
    {
        public string Root { get; } = TestPaths.NewTempDirectory();
        public string Exports => Path.Combine(Root, "Exports");
        public ClipRepository Clips { get; }
        public int Prepared { get; private set; }
        private readonly EditExporter _exporter;

        public World()
        {
            var database = new Database(Path.Combine(Root, "library.db"));
            database.Initialize();
            Clips = new ClipRepository(database);
            var library = new ClipLibrary(Clips, new EditProjectStore(Path.Combine(Root, "edits")), Path.Combine(Root, "thumbs"), Ffmpeg.Tools, File.Delete);
            _exporter = new EditExporter(Ffmpeg.Tools, library, Clips);
        }

        /// <summary>A 4 s clip in the Library, opened as an edit.</summary>
        public async Task<EditProject> OpenClipAsync()
        {
            var path = Path.Combine(Root, "clip.mp4");
            var made = await Ffmpeg.Tools.RunFfmpegAsync(["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30", "-f", "lavfi", "-i", "anullsrc",
                "-t", "4", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", path], default);
            Assert.Equal(0, made.ExitCode);
            var info = await Ffmpeg.Tools.ProbeAsync(path);
            var parent = new ClipRecord { Id = "parent", FilePath = path, Title = "clip", Game = "Some Game", CreatedUtc = DateTime.UtcNow };
            Clips.Upsert(parent);
            var video = EditProject.MediaFromProbe(path, info);
            return new EditProject
            {
                Id = "e", Name = "My edit", SourceClipId = parent.Id, Media = [video],
                Timeline = new Timeline
                {
                    Canvas = new CanvasSettings { Width = video.Width, Height = video.Height, Fps = 30 },
                    Clips = [new TimelineClip { Id = "c", MediaId = video.Id, Duration = video.Duration }],
                },
            };
        }

        public Task<EditExport> ExportAsync(EditProject project, CancellationToken cancellationToken = default) =>
            _exporter.ExportAsync(project, Root, () =>
            {
                Prepared++;
                return Task.FromResult(new RenderSetup("libx264", new Dictionary<string, TextImage>()));
            }, (_, _) => false, new Progress<double>(), cancellationToken);
    }

    [FfmpegTheory]
    [InlineData(ExportKind.Copy, 0)]
    [InlineData(ExportKind.Render, 1)]
    public async Task Export_AddsANewFileOfTheSameGame(ExportKind kind, int prepared)
    {
        var world = new World();
        var project = await world.OpenClipAsync();
        project = project with { Export = project.Export with { Quality = kind == ExportKind.Copy ? ClipForge.Core.Media.ExportQuality.Original : ClipForge.Core.Media.ExportQuality.Small } };

        var first = await world.ExportAsync(project);
        var second = await world.ExportAsync(project);

        Assert.NotEqual(first.Path, second.Path);
        Assert.Equal(world.Exports, Path.GetDirectoryName(first.Path));
        Assert.InRange(first.Info.DurationSeconds, 3.8, 4.2);
        Assert.Equal(2 * prepared, world.Prepared); // a copy doesn't look for an encoder
        var entry = world.Clips.GetByPath(first.Path)!;
        Assert.Equal((ClipKind.Export, "Some Game", "parent"), (entry.Kind, entry.Game, entry.ParentId));
    }

    public enum ExportKind { Copy, Render }

    [FfmpegFact]
    public async Task Export_Canceled_LeavesNothingBehind()
    {
        var world = new World();
        var project = await world.OpenClipAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.ExportAsync(project, new CancellationToken(canceled: true)));

        Assert.True(!Directory.Exists(world.Exports) || Directory.GetFiles(world.Exports).Length == 0);
        Assert.Single(world.Clips.All());
    }
}
