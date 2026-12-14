namespace ClipForge.Core.Transcription;

/// <summary>One downloadable Whisper model in whisper.cpp's ggml format.</summary>
/// <param name="Id">Stable id stored in settings ("tiny", "turbo", ...).</param>
/// <param name="SizeBytes">Exact size, used to recognise the file and show download size.</param>
/// <param name="Sha256">Lower-case hex, pinned from Hugging Face's LFS metadata.</param>
/// <param name="MemoryNote">Roughly how much RAM it needs while running (whisper.cpp README).</param>
/// <param name="Summary">Plain speed/accuracy trade-off for the settings list.</param>
public sealed record WhisperModel(
    string Id,
    string Name,
    string FileName,
    long SizeBytes,
    string Sha256,
    string MemoryNote,
    string Summary)
{
    public Uri DownloadUri => new($"{WhisperModels.RepositoryUrl}/resolve/main/{FileName}");
}

/// <summary>
/// The six models users can choose from. Fixed and pinned rather than read
/// from the network: the app must work offline, and a pinned hash is what
/// lets a downloaded or hand-copied file be trusted.
///
/// Sizes/hashes: huggingface.co/api/models/ggerganov/whisper.cpp/tree/main
/// (lfs.size / lfs.oid), checked 2026-12-11. If upstream ever replaces a
/// file, downloads fail the hash check instead of silently using something
/// else; update the entry here.
/// </summary>
public static class WhisperModels
{
    public const string RepositoryUrl = "https://huggingface.co/ggerganov/whisper.cpp";

    public static IReadOnlyList<WhisperModel> All { get; } =
    [
        new("tiny", "Tiny", "ggml-tiny.bin", 77_691_713,
            "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21",
            "about 400 MB of memory", "Fastest. Fine for clear speech, makes more mistakes."),
        new("base", "Base", "ggml-base.bin", 147_951_465,
            "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe",
            "about 500 MB of memory", "Fast, and a good place to start."),
        new("small", "Small", "ggml-small.bin", 487_601_967,
            "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b",
            "about 1 GB of memory", "Noticeably more accurate, still quick on most PCs."),
        new("medium", "Medium", "ggml-medium.bin", 1_533_763_059,
            "6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208",
            "about 2.6 GB of memory", "Accurate, but slow on a long recording."),
        new("large", "Large", "ggml-large-v3.bin", 3_095_033_483,
            "64d182b440b98d5203c4f9bd541544d84c605196c4f7b845dfa11fb23594d1e2",
            "about 4.7 GB of memory", "Most accurate, and the slowest by far."),
        new("turbo", "Turbo", "ggml-large-v3-turbo.bin", 1_624_555_275,
            "1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69",
            "about 2.5 GB of memory", "Close to Large, several times faster."),
    ];

    public static WhisperModel? Find(string? id) =>
        All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
}
