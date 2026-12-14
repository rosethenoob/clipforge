using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClipForge.Core.Updates;

/// <summary>An update can't be used. The message is for the user.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>GitHub couldn't be reached. That passes by itself, so it's only worth mentioning to someone who is waiting.</summary>
    public bool IsConnection => InnerException is HttpRequestException;
}

/// <summary>One file of a release on GitHub.</summary>
public sealed record UpdateFile(string Name, long Size, string Sha256);

/// <summary>
/// What a release says about itself: its version, and the size and hash of the files that install it.
/// </summary>
/// <remarks>
/// Every release has this as <see cref="FileName"/>, signed with a key that exists only on the developer's PC
/// (scripts\update-file.cs). ClipForge has the public half. Somebody who gets into the GitHub account could replace the
/// files, but not make ClipForge run them.
///
/// The envelope is <c>{ "payload": "...", "signature": "..." }</c> with the payload as a string inside the JSON, because
/// the signature covers exact bytes and JSON can be written in more than one way.
/// </remarks>
/// <param name="Files">The list of every file in the portable zip (<see cref="PackedFiles"/>), for updates that only fetch what changed.</param>
/// <param name="Changelog">The newest part of CHANGELOG.md, so people can read what's new before they update.</param>
public sealed partial record UpdateManifest(Version Version, UpdateFile Portable, string Changelog = "", UpdateFile? Files = null)
{
    public const string FileName = "ClipForge-update.json";
    /// <summary>Far more than it ever needs. Nothing bigger is read or parsed.</summary>
    public const int MaxBytes = 64 * 1024;
    /// <summary>Many times today's package. A wrong size in a release must not fill the drive.</summary>
    private const long MaxFileBytes = 2L * 1024 * 1024 * 1024;

    private const string NotUsable = "The update file on GitHub is damaged or isn't from ClipForge's developer, so ClipForge won't use it.";

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private sealed record Envelope(string Payload, string Signature);

    private sealed record Payload(string Version, UpdateFile Portable, string Changelog = "", UpdateFile? Files = null);

    /// <summary>"0.2.0": always three parts, since .NET otherwise counts 0.2 as older than 0.2.0.</summary>
    public string VersionText => Version.ToString(3);

    /// <summary>Checks the signature first, then every value. Nothing in an unsigned file is looked at.</summary>
    /// <param name="publicKey">PEM.</param>
    /// <exception cref="UpdateException">The file isn't signed with ClipForge's key, or it's damaged.</exception>
    public static UpdateManifest Read(string envelope, string publicKey)
    {
        try
        {
            var signed = JsonSerializer.Deserialize<Envelope>(envelope, Json) ?? throw new UpdateException(NotUsable);
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKey);
            if (!key.VerifyData(Encoding.UTF8.GetBytes(signed.Payload), Convert.FromBase64String(signed.Signature), HashAlgorithmName.SHA256))
                throw new UpdateException(NotUsable);
            var payload = JsonSerializer.Deserialize<Payload>(signed.Payload, Json) ?? throw new UpdateException(NotUsable);
            return new UpdateManifest(ParseVersion(payload.Version), Checked(payload.Portable, ".zip"), payload.Changelog,
                payload.Files is { } files ? Checked(files, ".json") : null);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException or ArgumentException)
        {
            throw new UpdateException(NotUsable, ex);
        }
    }

    /// <summary>Makes the signed file for a release. Only the release script has a key to call this with.</summary>
    public string Sign(ECDsa privateKey)
    {
        var payload = JsonSerializer.Serialize(new Payload(VersionText, Portable, Changelog, Files), Json);
        var signature = Convert.ToBase64String(privateKey.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256));
        return JsonSerializer.Serialize(new Envelope(payload, signature), Json);
    }

    public static Version ParseVersion(string text)
    {
        if (!ThreeParts().IsMatch(text))
            throw new UpdateException(NotUsable);
        return Version.Parse(text);
    }

    private static UpdateFile Checked(UpdateFile file, string extension)
    {
        // The name becomes part of an address and of a path on this PC, so it can only be a plain file name.
        var isFine = PlainName().IsMatch(file.Name) && file.Name.EndsWith(extension, StringComparison.Ordinal)
            && file.Size is > 0 and <= MaxFileBytes && Hash().IsMatch(file.Sha256);
        return isFine ? file : throw new UpdateException(NotUsable);
    }

    [GeneratedRegex(@"\A[0-9]{1,5}(\.[0-9]{1,5}){2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ThreeParts();

    [GeneratedRegex(@"\AClipForge-[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainName();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Hash();
}

/// <summary>The addresses of ClipForge's releases.</summary>
/// <param name="Releases">For example https://github.com/owner/repo/releases.</param>
public sealed record UpdateFeed(string Releases)
{
    /// <summary>GitHub sends this on to the newest full release. Unlike its API, it has no hourly limit and needs no account.</summary>
    public Uri Manifest => new($"{Releases}/latest/download/{UpdateManifest.FileName}");

    /// <summary>By version, not "latest": a release published meanwhile would otherwise swap the file halfway through.</summary>
    public Uri Download(UpdateManifest update, UpdateFile file) => new($"{Releases}/download/v{update.VersionText}/{file.Name}");

    public string NotesPage(Version version) => $"{Releases}/tag/v{version.ToString(3)}";

    public string DownloadPage => $"{Releases}/latest";
}
