using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ClipForge.Core.Settings;
using ClipForge.Core.Updates;

namespace ClipForge.Tests;

/// <summary>The signed release file, the rules for updates, downloading one, and updating a folder.</summary>
public sealed class UpdateTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string AnyHash = new('a', 64);

    private readonly string _dir = TestPaths.NewTempDirectory();
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private string PublicKey => _key.ExportSubjectPublicKeyInfoPem();

    public void Dispose()
    {
        _key.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static UpdateManifest Manifest(string version = "0.2.0", UpdateFile? portable = null) => new(new Version(version),
        portable ?? new UpdateFile("ClipForge-0.2.0-portable.zip", 200, AnyHash));

    // ---- The signed file -------------------------------------------------------

    [Fact]
    public void Manifest_SignedWithOurKey_ReadsBack()
    {
        var update = Manifest() with { Changelog = "## 0.2.0 (2026-12-14)\n\n- Faster \"saves\" ✓\n" };
        Assert.Equal(update, UpdateManifest.Read(update.Sign(_key), PublicKey));
        Assert.Equal("0.2.0", update.VersionText);
    }

    [Fact]
    public void Manifest_SignedWithAnotherKey_IsRefused()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<UpdateException>(() => UpdateManifest.Read(Manifest().Sign(other), PublicKey));
    }

    [Fact]
    public void Manifest_ChangedAfterSigning_IsRefused()
    {
        var changed = Manifest().Sign(_key).Replace(AnyHash, new string('b', 64), StringComparison.Ordinal);
        Assert.Contains("bbbb", changed);
        Assert.Throws<UpdateException>(() => UpdateManifest.Read(changed, PublicKey));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("<!DOCTYPE html>")]
    [InlineData("""{"payload":null,"signature":null}""")]
    [InlineData("""{"payload":"{}","signature":"not base64!"}""")]
    [InlineData("""{"payload":"{}","signature":""}""")]
    public void Manifest_NotASignedFile_IsRefused(string text) =>
        Assert.Throws<UpdateException>(() => UpdateManifest.Read(text, PublicKey));

    [Theory]
    [InlineData(@"ClipForge-..\..\evil.zip", 100)]
    [InlineData("ClipForge-a/../evil.zip", 100)]
    [InlineData("ClipForge-a..zip", 100)]
    [InlineData("portable.zip", 100)]
    [InlineData("ClipForge-Setup-0.2.0.exe", 100)] // not a zip
    [InlineData("ClipForge-0.2.0-portable.zip\n", 100)]
    [InlineData("ClipForge-0.2.0-portable.zip", 0)]
    [InlineData("ClipForge-0.2.0-portable.zip", long.MaxValue)]
    public void Manifest_BadFile_IsRefusedEvenIfSigned(string name, long size) =>
        Assert.Throws<UpdateException>(() => UpdateManifest.Read(Manifest(portable: new UpdateFile(name, size, AnyHash)).Sign(_key), PublicKey));

    [Theory]
    [InlineData("0.2")]
    [InlineData("0.2.0.1")]
    [InlineData("0.2.0-beta")]
    [InlineData(" 0.2.0")]
    [InlineData("-1.2.0")]
    [InlineData("99999999999.0.0")]
    public void ParseVersion_NotThreeNumbers_IsRefused(string text) => Assert.Throws<UpdateException>(() => UpdateManifest.ParseVersion(text));

    [Fact]
    public void Feed_Addresses_PointAtTheRelease()
    {
        var feed = new UpdateFeed("https://example.com/releases");
        var update = Manifest();
        Assert.Equal("https://example.com/releases/latest/download/ClipForge-update.json", feed.Manifest.ToString());
        Assert.Equal("https://example.com/releases/download/v0.2.0/ClipForge-0.2.0-portable.zip", feed.Download(update, update.Portable).ToString());
        Assert.Equal("https://example.com/releases/tag/v0.2.0", feed.NotesPage(update.Version));
    }

    // ---- When to check ---------------------------------------------------------

    [Theory]
    [InlineData(UpdateMode.Notify, null, null, true)] // never checked
    [InlineData(UpdateMode.Off, null, null, false)]
    [InlineData(UpdateMode.Notify, 23, null, false)]
    [InlineData(UpdateMode.Automatic, 24, null, true)]
    [InlineData(UpdateMode.Notify, 24, 0, false)] // just failed
    [InlineData(UpdateMode.Notify, 24, 1, true)]
    [InlineData(UpdateMode.Notify, -5, null, true)] // the clock was set back
    public void IsCheckDue_OnceADay(UpdateMode mode, int? hoursSinceCheck, int? hoursSinceFailure, bool expected) =>
        Assert.Equal(expected, UpdatePolicy.IsCheckDue(mode, HoursAgo(hoursSinceCheck), HoursAgo(hoursSinceFailure), Now));

    private static DateTime? HoursAgo(int? hours) => hours is { } h ? Now.AddHours(-h) : null;

    [Theory]
    [InlineData(UpdateMode.Automatic, UpdateStage.Available, false, true)]
    [InlineData(UpdateMode.Automatic, UpdateStage.Available, true, false)] // playing or recording
    [InlineData(UpdateMode.Notify, UpdateStage.Available, false, false)]
    [InlineData(UpdateMode.Automatic, UpdateStage.Failed, false, false)]
    [InlineData(UpdateMode.Automatic, UpdateStage.Ready, false, false)]
    public void MayDownloadByItself_OnlyWhenChosenAndIdle(UpdateMode mode, UpdateStage stage, bool isBusy, bool expected) =>
        Assert.Equal(expected, UpdatePolicy.MayDownloadByItself(mode, stage, isBusy, null, Now));

    // ---- When to install -------------------------------------------------------

    private static readonly UpdateState Ready = new() { ReadyVersion = "0.2.0" };
    private static readonly Version Next = new("0.2.0");

    [Fact]
    public void MayInstall_DownloadedByItself_NeedsTheAutomaticSettingStillOn()
    {
        Assert.True(UpdatePolicy.MayInstall(UpdateMode.Automatic, Ready, Next));
        Assert.False(UpdatePolicy.MayInstall(UpdateMode.Notify, Ready, Next));
        Assert.False(UpdatePolicy.MayInstall(UpdateMode.Off, Ready, Next));
    }

    [Fact]
    public void MayInstall_AskedFor_WhateverTheSetting() =>
        Assert.All(Enum.GetValues<UpdateMode>(), mode => Assert.True(UpdatePolicy.MayInstall(mode, Ready with { AskedFor = true }, Next)));

    [Fact]
    public void MayInstall_OnlyTheVersionThatsReady() =>
        Assert.False(UpdatePolicy.MayInstall(UpdateMode.Automatic, Ready with { AskedFor = true }, new Version("0.3.0")));

    [Fact]
    public void MayInstall_TriedBefore_NotAgain()
    {
        var tried = Ready with { AskedFor = true, AttemptedVersion = "0.2.0" };
        Assert.False(UpdatePolicy.MayInstall(UpdateMode.Automatic, tried, Next));
        Assert.True(UpdatePolicy.HasFailed(tried, Next));
        Assert.False(UpdatePolicy.HasFailed(tried, new Version("0.3.0"))); // a newer one gets its own try
    }

    // ---- The bar ---------------------------------------------------------------

    [Theory]
    [InlineData(UpdateMode.Notify, UpdateStage.Available, true, true)]
    [InlineData(UpdateMode.Notify, UpdateStage.None, true, false)]
    [InlineData(UpdateMode.Notify, UpdateStage.Downloading, true, true)]
    [InlineData(UpdateMode.Automatic, UpdateStage.Available, true, false)]
    [InlineData(UpdateMode.Automatic, UpdateStage.Available, false, true)] // ClipForge can't do it, so the user has to
    [InlineData(UpdateMode.Automatic, UpdateStage.Downloading, true, false)]
    [InlineData(UpdateMode.Automatic, UpdateStage.Ready, true, true)]
    [InlineData(UpdateMode.Automatic, UpdateStage.Failed, true, true)]
    [InlineData(UpdateMode.Off, UpdateStage.Available, true, false)]
    [InlineData(UpdateMode.Off, UpdateStage.Ready, true, true)]
    public void ShowBanner_PerModeAndStage(UpdateMode mode, UpdateStage stage, bool canInstall, bool expected)
    {
        Assert.Equal(expected, UpdatePolicy.ShowBanner(new UpdateSettings { Mode = mode }, stage, canInstall, Next, null));
        Assert.False(UpdatePolicy.ShowBanner(new UpdateSettings { Mode = mode, ShowBanner = false }, stage, canInstall, Next, null));
    }

    [Fact]
    public void ShowBanner_Closed_ComesBackForANewerVersion()
    {
        Assert.False(UpdatePolicy.ShowBanner(new UpdateSettings(), UpdateStage.Available, true, Next, closedVersion: new Version("0.2.0")));
        Assert.True(UpdatePolicy.ShowBanner(new UpdateSettings(), UpdateStage.Available, true, new Version("0.3.0"), closedVersion: Next));
    }

    // ---- Settings and state ----------------------------------------------------

    [Fact]
    public void Settings_FromBeforeUpdates_CheckAndShowTheBar()
    {
        var old = JsonSerializer.Deserialize<AppSettings>("""{"schemaVersion":2}""", SettingsStore.JsonOptions)!;
        Assert.Equal(new UpdateSettings { Mode = UpdateMode.Notify, ShowBanner = true }, old.Updates);
    }

    [Fact]
    public void Settings_UnknownMode_NeverTurnsIntoAutomatic()
    {
        var (valid, _) = SettingsValidator.Validate(new AppSettings { Updates = new UpdateSettings { Mode = (UpdateMode)99, ShowBanner = false } });
        Assert.Equal(new UpdateSettings { Mode = UpdateMode.Notify, ShowBanner = false }, valid.Updates);
    }

    [Fact]
    public void State_SavesAndLoads_AndADamagedFileCountsAsNone()
    {
        var store = new UpdateStateStore(Path.Combine(_dir, "updates"));
        Assert.Equal(new UpdateState(), store.Load());
        var state = new UpdateState { LastCheckUtc = Now, Release = "{\"a\":\"b\"}", ReadyVersion = "0.2.0", AskedFor = true, AttemptedVersion = "0.1.9" };
        store.Save(state);
        store.Save(state);
        Assert.Equal(state, store.Load());
        File.WriteAllText(store.Path, "{ torn");
        Assert.Equal(new UpdateState(), store.Load());
    }

    // ---- Checking and downloading ----------------------------------------------

    /// <summary>A made-up GitHub. Answers with <c>answer(request)</c>, and 404 for null.</summary>
    private sealed class FakeGitHub(Func<HttpRequestMessage, HttpResponseMessage?> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        /// <summary>One file, with support for ranges like GitHub's.</summary>
        public static FakeGitHub With(byte[] file) => new(request => Part(request, file));

        public static HttpResponseMessage Part(HttpRequestMessage request, byte[] file)
        {
            var range = request.Headers.Range?.Ranges.First();
            var start = (int)(range?.From ?? 0);
            var end = (int)(range?.To ?? file.Length - 1);
            return new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new ByteArrayContent(file, start, end - start + 1) };
        }
    }

    private UpdateClient Client(HttpMessageHandler github) => new(new HttpClient(github), new UpdateFeed("https://example.com/releases"), PublicKey, _dir);

    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    [Fact]
    public async Task Check_ReturnsTheSignedFile_AndSaysNothingAboutThisPc()
    {
        var signed = Manifest().Sign(_key);
        var github = new FakeGitHub(_ => Text(signed));
        Assert.Equal(signed, await Client(github).CheckAsync(default));
        var request = Assert.Single(github.Requests);
        Assert.Equal("https://example.com/releases/latest/download/ClipForge-update.json", request.RequestUri!.ToString());
        Assert.Empty(request.Headers);
    }

    [Fact]
    public async Task Check_ReleaseWithoutTheFile_IsNoUpdate() => Assert.Equal("", await Client(new FakeGitHub(_ => null)).CheckAsync(default));

    [Fact]
    public async Task Check_Problems_AreExplained()
    {
        var error = await Assert.ThrowsAsync<UpdateException>(() => Client(new FakeGitHub(_ => new HttpResponseMessage(HttpStatusCode.BadGateway))).CheckAsync(default));
        Assert.Contains("502", error.Message);
        Assert.True(error.IsConnection);
        error = await Assert.ThrowsAsync<UpdateException>(() => Client(new FakeGitHub(_ => throw new HttpRequestException("no route"))).CheckAsync(default));
        Assert.Contains("internet connection", error.Message);
        error = await Assert.ThrowsAsync<UpdateException>(() => Client(new FakeGitHub(_ => Text("<html>"))).CheckAsync(default));
        Assert.False(error.IsConnection);
    }

    [Fact]
    public async Task Check_HugeAnswer_IsNotRead() =>
        await Assert.ThrowsAsync<UpdateException>(() => Client(new FakeGitHub(_ => Text(new string(' ', UpdateManifest.MaxBytes + 1) + Manifest().Sign(_key)))).CheckAsync(default));

    private static (UpdateFile File, byte[] Bytes) FakeInstaller()
    {
        var bytes = new byte[300_000];
        new Random(3).NextBytes(bytes);
        return (new UpdateFile("ClipForge-0.2.0-portable.zip", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes))), bytes);
    }

    [Fact]
    public async Task Download_GoesOnWhereItStopped_ThenIsntRepeated()
    {
        var (file, bytes) = FakeInstaller();
        await File.WriteAllBytesAsync(Path.Combine(_dir, file.Name + ".part"), bytes[..100_000]);
        var github = FakeGitHub.With(bytes);
        var path = await Client(github).DownloadAsync(Manifest(portable: file), file, null, default);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(100_000, Assert.Single(github.Requests).Headers.Range!.Ranges.Single().From);
        Assert.Equal(path, await Client(github).DownloadAsync(Manifest(portable: file), file, null, default));
        Assert.Single(github.Requests);
    }

    [Fact]
    public async Task Download_WrongContents_IsDeleted()
    {
        var (file, bytes) = FakeInstaller();
        bytes[5] ^= 1;
        var error = await Assert.ThrowsAsync<UpdateException>(() => Client(FakeGitHub.With(bytes)).DownloadAsync(Manifest(portable: file), file, null, default));
        Assert.Contains("was damaged", error.Message);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Download_CutShort_KeepsWhatArrived()
    {
        var (file, bytes) = FakeInstaller();
        var error = await Assert.ThrowsAsync<UpdateException>(() => Client(FakeGitHub.With(bytes[..1000])).DownloadAsync(Manifest(portable: file), file, null, default));
        Assert.Contains("ended early", error.Message);
        Assert.Equal(1000, new FileInfo(Path.Combine(_dir, file.Name + ".part")).Length);
    }

    [Fact]
    public async Task IsIntact_FileChangedAfterTheDownload_IsNoticed()
    {
        var (file, bytes) = FakeInstaller();
        var path = await Client(FakeGitHub.With(bytes)).DownloadAsync(Manifest(portable: file), file, null, default);
        Assert.True(await UpdateClient.IsIntactAsync(path, file));
        bytes[7] ^= 1;
        await File.WriteAllBytesAsync(path, bytes);
        Assert.False(await UpdateClient.IsIntactAsync(path, file));
    }

    // ---- Updating a folder -----------------------------------------------------

    private string App => Path.Combine(_dir, "App");

    private void Put(string root, string file, string text)
    {
        var path = Path.Combine(root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>An old portable ClipForge with the user's data, and a zip with a new one, unpacked next to it.</summary>
    private void PrepareFolder()
    {
        foreach (var file in new[] { "ClipForge.exe", "ClipForge.dll", @"engine\obs.dll", @"engine\gone.dll", @"tools\ffmpeg.exe", "portable.txt" })
            Put(App, file, "old " + file);
        Put(App, @"data\settings.json", "mine");
        Put(App, "my notes.txt", "mine");
        var source = Path.Combine(_dir, "new", "ClipForge");
        foreach (var file in new[] { "ClipForge.exe", "ClipForge.dll", @"engine\obs.dll", @"engine\sub\added.dll", @"tools\ffmpeg.exe", "portable.txt", @"data\settings.json" })
            Put(source, file, "new " + file);
        var zip = Path.Combine(_dir, "update.zip");
        ZipFile.CreateFromDirectory(Path.GetDirectoryName(source)!, zip);
        FolderUpdate.Unpack(zip, App, "0.2.0");
    }

    private Dictionary<string, string> Contents() => Directory.EnumerateFiles(App, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(App, f)).Where(f => !f.StartsWith(FolderUpdate.WorkFolder, StringComparison.Ordinal))
        .ToDictionary(f => f, f => File.ReadAllText(Path.Combine(App, f)));

    [Fact]
    public void FolderUpdate_ReplacesClipForge_AndNothingElse()
    {
        PrepareFolder();
        Assert.True(FolderUpdate.IsUnpacked(App, "0.2.0"));
        Assert.False(FolderUpdate.IsUnpacked(App, "0.3.0"));
        FolderUpdate.Apply(App);
        Assert.Equal(new Dictionary<string, string>
        {
            ["ClipForge.exe"] = "new ClipForge.exe",
            ["ClipForge.dll"] = "new ClipForge.dll",
            [@"engine\obs.dll"] = @"new engine\obs.dll",
            [@"engine\sub\added.dll"] = @"new engine\sub\added.dll",
            [@"tools\ffmpeg.exe"] = @"new tools\ffmpeg.exe",
            ["portable.txt"] = "old portable.txt",
            [@"data\settings.json"] = "mine",
            ["my notes.txt"] = "mine",
        }.OrderBy(p => p.Key), Contents().OrderBy(p => p.Key));
        FolderUpdate.CleanUp(App);
        Assert.False(Directory.Exists(Path.Combine(App, FolderUpdate.WorkFolder)));
    }

    [Fact]
    public void FolderUpdate_NotPortable_DoesntBecomePortable()
    {
        PrepareFolder();
        File.Delete(Path.Combine(App, "portable.txt"));
        FolderUpdate.Apply(App);
        Assert.False(File.Exists(Path.Combine(App, "portable.txt")));
    }

    [Theory]
    [InlineData(@"tools\ffmpeg.exe")] // among the last to be moved away
    [InlineData(@"engine\gone.dll")] // a leftover
    public void FolderUpdate_FileInUse_PutsEverythingBack(string busy)
    {
        PrepareFolder();
        var before = Contents();
        using (new FileStream(Path.Combine(App, busy), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => FolderUpdate.Apply(App, TimeSpan.Zero));
        Assert.Equal(before.OrderBy(p => p.Key), Contents().OrderBy(p => p.Key));
        FolderUpdate.Apply(App); // and it can be tried again
        Assert.Equal("new ClipForge.exe", Contents()["ClipForge.exe"]);
    }

    [Fact]
    public void FolderUpdate_ZipWithoutClipForge_IsntUsed()
    {
        PrepareFolder();
        Put(Path.Combine(_dir, "other"), "readme.txt", "hello");
        var zip = Path.Combine(_dir, "other.zip");
        ZipFile.CreateFromDirectory(Path.Combine(_dir, "other"), zip);
        Assert.Throws<UpdateException>(() => FolderUpdate.Unpack(zip, App, "0.3.0"));
        Assert.False(FolderUpdate.IsUnpacked(App, "0.3.0"));
        Assert.False(FolderUpdate.IsUnpacked(App, "0.2.0"));
    }

    // ---- Only what changed -----------------------------------------------------

    private static string Big(int seed)
    {
        var random = new Random(seed);
        return string.Concat(Enumerable.Range(0, 400_000).Select(_ => (char)('!' + random.Next(90))));
    }

    /// <summary>An old ClipForge, and a release of a new one that only differs in a few small files.</summary>
    private (UpdateManifest Update, byte[] Zip, byte[] List) PrepareRelease()
    {
        foreach (var (file, text) in new[] { ("ClipForge.exe", "old"), ("runtime.dll", "same"), (@"engine\a-big.dll", Big(1)), (@"engine\gone.dll", "old"), (@"tools\z.exe", "old"), ("portable.txt", "mine"), (@"data\settings.json", "mine") })
            Put(App, file, text);
        var source = Path.Combine(_dir, "new", "ClipForge");
        foreach (var (file, text) in new[] { ("ClipForge.exe", "new"), ("README.txt", "new"), ("runtime.dll", "same"), (@"engine\a-big.dll", Big(1)), (@"engine\sub\added.dll", "new"), (@"tools\z.exe", "new"), ("portable.txt", "theirs") })
            Put(source, file, text);
        var path = Path.Combine(_dir, "ClipForge-0.2.0-portable.zip");
        ZipFile.CreateFromDirectory(Path.GetDirectoryName(source)!, path);
        var list = System.Text.Encoding.UTF8.GetBytes(PackedFiles.FromZip(path).Write());
        var zip = File.ReadAllBytes(path);
        File.Delete(path);
        UpdateFile Describe(string name, byte[] bytes) => new(name, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return (Manifest(portable: Describe("ClipForge-0.2.0-portable.zip", zip)) with { Files = Describe("ClipForge-0.2.0-files.json", list) }, zip, list);
    }

    private static FakeGitHub Release(byte[] zip, byte[] list) => new(request => FakeGitHub.Part(request, request.RequestUri!.AbsolutePath.EndsWith(".json", StringComparison.Ordinal) ? list : zip));

    [Fact]
    public async Task Changes_OnlyThoseAreDownloaded_AndTheFolderEndsUpNew()
    {
        var (update, zip, list) = PrepareRelease();
        var github = Release(zip, list);
        var untouched = File.GetLastWriteTimeUtc(Path.Combine(App, @"engine\a-big.dll"));
        Assert.Equal(update, UpdateManifest.Read(update.Sign(_key), PublicKey));

        Assert.True(await Client(github).PrepareChangesAsync(update, App, null, default));

        var fetched = github.Requests.Where(r => r.Headers.Range is not null).Select(r => r.Headers.Range!.Ranges.Single()).ToList();
        Assert.All(github.Requests.Where(r => r.RequestUri!.AbsolutePath.EndsWith(".zip", StringComparison.Ordinal)), r => Assert.NotNull(r.Headers.Range));
        Assert.InRange(fetched.Sum(r => r.To!.Value - r.From!.Value + 1), 1, 5_000); // of more than 300,000
        Assert.Equal("old", Contents()["ClipForge.exe"]);
        FolderUpdate.Apply(App);
        Assert.Equal(new Dictionary<string, string>
        {
            ["ClipForge.exe"] = "new", ["README.txt"] = "new", ["runtime.dll"] = "same", [@"engine\a-big.dll"] = Big(1), [@"engine\sub\added.dll"] = "new",
            [@"tools\z.exe"] = "new", ["portable.txt"] = "mine", [@"data\settings.json"] = "mine",
        }.OrderBy(p => p.Key), Contents().OrderBy(p => p.Key));
        Assert.Equal(untouched, File.GetLastWriteTimeUtc(Path.Combine(App, @"engine\a-big.dll")));
    }

    [Fact]
    public async Task Changes_InstalledCopy_TellsTheUninstallerWhatWasAdded()
    {
        var (update, zip, list) = PrepareRelease();
        Put(App, "unins000.exe", "setup");
        Assert.True(await Client(Release(zip, list)).PrepareChangesAsync(update, App, null, default));
        FolderUpdate.Apply(App);
        Assert.Equal([@"engine\sub\added.dll"], File.ReadAllLines(Path.Combine(App, "added-files.txt")));
        Assert.False(File.Exists(Path.Combine(App, "README.txt"))); // it's for people who unzip ClipForge
    }

    [Fact]
    public async Task Changes_Damaged_AreNotUsed()
    {
        var (update, zip, list) = PrepareRelease();
        var at = PackedFiles.Read(System.Text.Encoding.UTF8.GetString(list)).Files.Single(f => f.Path == "tools/z.exe").Offset;
        zip[at + 1] ^= 1;
        Assert.False(await Client(Release(zip, list)).PrepareChangesAsync(update, App, null, default));
        Assert.False(FolderUpdate.IsUnpacked(App, "0.2.0"));
        list[200] ^= 1;
        Assert.False(await Client(Release(zip, list)).PrepareChangesAsync(update, App, null, default));
    }

    [Fact]
    public async Task Changes_WhenTheWholePackageIsNeeded_SayNo()
    {
        var (update, zip, list) = PrepareRelease();
        Assert.False(await Client(Release(zip, list)).PrepareChangesAsync(update with { Files = null }, App, null, default)); // a release without a list
        // A server that ignores the range and sends everything.
        Assert.False(await Client(new FakeGitHub(r => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(r.RequestUri!.AbsolutePath.EndsWith(".json", StringComparison.Ordinal) ? list : zip) }))
            .PrepareChangesAsync(update, App, null, default));
        Put(App, @"engine\a-big.dll", "something else"); // nearly everything is different
        Assert.False(await Client(Release(zip, list)).PrepareChangesAsync(update, App, null, default));
        Assert.False(FolderUpdate.IsUnpacked(App, "0.2.0"));
    }

    [Fact]
    public async Task Changes_ConnectionLost_GoesOnFromThereNextTime()
    {
        var (update, zip, list) = PrepareRelease();
        var parts = 0;
        var flaky = new FakeGitHub(request => request.RequestUri!.AbsolutePath.EndsWith(".json", StringComparison.Ordinal) ? FakeGitHub.Part(request, list)
            : ++parts == 1 ? FakeGitHub.Part(request, zip) : throw new HttpRequestException("gone"));
        var error = await Assert.ThrowsAsync<UpdateException>(() => Client(flaky).PrepareChangesAsync(update, App, null, default));
        Assert.True(error.IsConnection);
        Assert.Equal(2, parts);
        Assert.False(FolderUpdate.IsUnpacked(App, "0.2.0"));
        var github = Release(zip, list);
        Assert.True(await Client(github).PrepareChangesAsync(update, App, null, default));
        Assert.Single(github.Requests, r => r.RequestUri!.AbsolutePath.EndsWith(".zip", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Changes_FileSpoiledSinceThen_StopsTheUpdateBeforeItStarts()
    {
        var (update, zip, list) = PrepareRelease();
        Assert.True(await Client(Release(zip, list)).PrepareChangesAsync(update, App, null, default));
        Put(App, @"engine\a-big.dll", "spoiled"); // it wasn't downloaded, since it was the same
        var before = Contents();
        Assert.ThrowsAny<IOException>(() => FolderUpdate.Apply(App, TimeSpan.Zero));
        Assert.Equal(before.OrderBy(p => p.Key), Contents().OrderBy(p => p.Key));
    }

    [Fact]
    public async Task Changes_FileSwappedAfterTheDownload_IsNotInstalled()
    {
        var (update, zip, list) = PrepareRelease();
        Assert.True(await Client(Release(zip, list)).PrepareChangesAsync(update, App, null, default));
        Assert.True(FolderUpdate.CanStart(App, "0.2.0"));
        Put(FolderUpdate.UnpackedFolder(App), "runtime.dll", "evil");
        Assert.False(FolderUpdate.CanStart(App, "0.2.0"));
        Put(FolderUpdate.UnpackedFolder(App), @"tools\z.exe", "evil");
        var before = Contents();
        Assert.ThrowsAny<IOException>(() => FolderUpdate.Apply(App, TimeSpan.Zero));
        Assert.Equal(before.OrderBy(p => p.Key), Contents().OrderBy(p => p.Key));
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("engine/../../evil.dll")]
    [InlineData("/evil.dll")]
    [InlineData("C:/evil.dll")]
    [InlineData(@"..\evil.dll")]
    [InlineData("engine//evil.dll")]
    [InlineData("engine/evil.dll ")]
    [InlineData("")]
    public void PackedFiles_PathOutOfTheFolder_IsRefused(string path)
    {
        PackedFiles With(string p) => new([new PackedFile(p, 1, AnyHash, 0, 1, false)]);
        Assert.Single(PackedFiles.Read(With("engine/data/fine.dll").Write()).Files);
        Assert.Throws<UpdateException>(() => PackedFiles.Read(With(path).Write()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"files\":[]}")]
    [InlineData("<html>")]
    public void PackedFiles_NotAList_IsRefused(string text) => Assert.Throws<UpdateException>(() => PackedFiles.Read(text));

    [Fact]
    public void BuiltInKey_IsAPublicKey()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Directory.Build.props")))
            root = root.Parent;
        var pem = File.ReadAllText(Path.Combine(root.FullName, "assets", "update-key.pem"));
        Assert.DoesNotContain("PRIVATE", pem);
        using var key = ECDsa.Create();
        key.ImportFromPem(pem);
        Assert.Equal(256, key.KeySize);
    }
}
