using ClipForge.Core.Media;

namespace ClipForge.Core.Editing;

/// <summary>
/// Finds which hardware video encoders actually work on this PC.
/// </summary>
/// <remarks>
/// ffmpeg lists AMF, NVENC and QSV whether or not the matching GPU and driver
/// are present, so a listed encoder can still fail at runtime. Each candidate
/// gets a tiny test encode (a few frames of a generated picture to the null
/// muxer); only those that succeed are offered. Done once per app run.
/// </remarks>
public static class EncoderProbe
{
    private static readonly string[] Candidates =
    [
        "h264_nvenc", "h264_amf", "h264_qsv", "hevc_nvenc", "hevc_amf", "hevc_qsv",
    ];

    private static Task<IReadOnlyList<string>>? _cached;

    public static Task<IReadOnlyList<string>> WorkingHardwareEncodersAsync(MediaTools media) =>
        _cached ??= ProbeAsync(media);

    private static async Task<IReadOnlyList<string>> ProbeAsync(MediaTools media)
    {
        var working = new List<string>();
        foreach (var encoder in Candidates)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var (exitCode, _) = await media.RunFfmpegAsync(
                [
                    "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=0.2",
                    "-c:v", encoder, "-f", "null", "-",
                ], timeout.Token).ConfigureAwait(false);
                if (exitCode == 0)
                    working.Add(encoder);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.ComponentModel.Win32Exception)
            {
                // A hung or missing encoder just isn't offered.
            }
        }
        return working;
    }

    /// <summary>The encoder to use for a choice and codec, given what works here.</summary>
    public static string Pick(EncoderChoice choice, VideoCodec codec, IReadOnlyList<string> workingHardware)
    {
        var cpu = codec == VideoCodec.Hevc ? "libx265" : "libx264";
        if (choice == EncoderChoice.Cpu)
            return cpu;
        var prefix = codec == VideoCodec.Hevc ? "hevc_" : "h264_";
        return workingHardware.FirstOrDefault(e => e.StartsWith(prefix, StringComparison.Ordinal)) ?? cpu;
    }

    public static string Describe(string encoder) => encoder switch
    {
        "h264_nvenc" or "hevc_nvenc" => "NVIDIA graphics card",
        "h264_amf" or "hevc_amf" => "AMD graphics card",
        "h264_qsv" or "hevc_qsv" => "Intel graphics",
        _ => "Processor (CPU)",
    };
}
