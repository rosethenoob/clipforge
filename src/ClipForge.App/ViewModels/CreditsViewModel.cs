using System;
using System.Collections.Generic;
using System.IO;
using ClipForge.App.Services;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <param name="Website">Where it comes from, or "" if there's no page to link to.</param>
public sealed record Credit(string Name, string By, string License = "", string Website = "");

public sealed record CreditGroup(string Title, IReadOnlyList<Credit> Credits);

/// <summary>
/// The people and projects ClipForge is built on. <c>docs\LICENSES.md</c> has the versions and the license details, so
/// something new in the package goes into both.
/// </summary>
public sealed partial class CreditsViewModel
{
    private static string LicenseFolder => Path.Combine(AppContext.BaseDirectory, "licenses");

    public string Version { get; } = $"Version {typeof(CreditsViewModel).Assembly.GetName().Version?.ToString(3)}";

    /// <summary>Only the packaged version has the folder.</summary>
    public bool HasLicenses { get; } = Directory.Exists(LicenseFolder);

    public IReadOnlyList<CreditGroup> Groups { get; } =
    [
        // The names are written the way the testers asked for them.
        new("Testers",
        [
            new("snow", ""),
            new("Michael", ""),
            new("Flitch / Fluf / flu / fluflitch", ""),
        ]),
        new("Recording and video",
        [
            new("OBS Studio", "Lain Bailey and the OBS Project contributors. ClipForge records with OBS's capture engine.", "GPL-2.0 or later", "https://obsproject.com"),
            new("FFmpeg", "The FFmpeg developers. Makes clips, previews and exports. Windows build by Gyan Doshi.", "GPL-3.0 and LGPL-2.1", "https://ffmpeg.org"),
            new("Flyleaf", "SuRGeoNix. Plays videos in the Library and Sessions, with a patched FFmpeg.", "LGPL-3.0 or later", "https://github.com/SuRGeoNix/Flyleaf"),
            new("Vortice and SharpGen", "Amer Koleci, Jeremy Koritzinsky, Alexandre Mutel and contributors. Connect Flyleaf to Direct3D.", "MIT", "https://github.com/amerkoleci/Vortice.Windows"),
            new("dav1d", "VideoLAN and the dav1d authors. Plays AV1 on PCs whose graphics card can't.", "BSD-2-Clause", "https://code.videolan.org/videolan/dav1d"),
            new("x264", "VideoLAN and the x264 team. Encodes video on the processor.", "GPL-2.0 or later", "https://www.videolan.org/developers/x264.html"),
            new("whisper.cpp", "Georgi Gerganov and contributors. Turns speech into text on your PC, with OpenAI's Whisper models.", "MIT", "https://github.com/ggml-org/whisper.cpp"),
        ]),
        new("Input overlay",
        [
            new("Input Overlay", "univrsal and contributors. The layouts and the idea behind showing your keys, mouse and controller.", "GPL-2.0", "https://github.com/univrsal/input-overlay"),
            new("SDL", "Sam Lantinga and contributors. Reads controllers.", "zlib", "https://www.libsdl.org"),
        ]),
        new("Overlay layouts",
        [
            new("DualSense", "Caro"),
            new("DualShock 3", "Moaaz Aboualyan", Website: "https://github.com/Moaaz-Aboualyan"),
            new("GameCube", "Button pictures by Bkacjios, from m-overlay", Website: "https://github.com/bkacjios/m-overlay"),
            new("GameSir G7 Pro", "Mobrin"),
            new("inphic mice", "Mapaler", Website: "https://github.com/Mapaler/OBS-input-overlay-preset-autogeneration"),
            new("NES", "AlkHacNar", Website: "https://obsproject.com/forum/members/alkhacnar.457634/"),
            new("NES, SNES and Game Boy pixel art", "Hazard296, adapted by otac0n"),
            new("SNES", "Adapted by mcronce", Website: "https://github.com/mcronce"),
            new("Switch Pro Controller", "Ezlo Picori", Website: "https://github.com/ezlo-picori"),
            new("Xbox controller", "Saikel Orado Liu", "CC0", "https://github.com/Saikel-Orado-Liu"),
            new("Xbox KBA minimal", "Farmer", Website: "https://farmlands.newgrounds.com"),
            new("Xbox One controller", "PinkFluffyXenomorph", Website: "https://github.com/PinkFluffyXenomorph"),
        ]),
        new("The app itself",
        [
            new(".NET, WPF and Microsoft.Data.Sqlite", "Microsoft and the .NET Foundation", "MIT", "https://dotnet.microsoft.com"),
            new("MVVM Toolkit", "The .NET Community Toolkit contributors", "MIT", "https://github.com/CommunityToolkit/dotnet"),
            new("SQLite", "D. Richard Hipp and the SQLite team. Keeps your library index.", "Public domain", "https://www.sqlite.org"),
            new("SQLitePCLRaw", "Eric Sink and contributors", "Apache-2.0", "https://github.com/ericsink/SQLitePCL.raw"),
            new("curl, librist, SRT, zlib and w32-pthreads", "Libraries that come with OBS Studio. The licenses folder has the details."),
        ]),
        new("Artwork",
        [
            // The free Flaticon license asks for this wording and the link.
            new("ClipForge icon", "Stop button icons created by sonnycandra - Flaticon", "Flaticon license", "https://www.flaticon.com/free-icons/stop-button"),
        ]),
    ];

    [RelayCommand]
    private static void OpenWebsite(string address) => ShellOpen.Open(address);

    [RelayCommand]
    private static void OpenLicenses() => ShellOpen.Open(LicenseFolder);
}
