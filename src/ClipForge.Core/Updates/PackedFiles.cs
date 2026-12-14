using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClipForge.Core.Updates;

/// <summary>One file of a new version, and where its compressed bytes are in the portable zip.</summary>
/// <param name="Path">Inside the ClipForge folder, with slashes: "engine/data/obs.dll".</param>
public sealed record PackedFile(string Path, long Size, string Sha256, long Offset, long PackedSize, bool IsCompressed);

/// <summary>
/// Every file of a new version. With it, ClipForge can tell which of them it has already and take only the others out of the
/// portable zip on GitHub, which is usually a few MB instead of about 200.
/// </summary>
/// <remarks>
/// It's a file of the release like the others: its hash is in the signed <see cref="UpdateManifest"/>, so nothing in it can be
/// changed afterward. The release script makes it (scripts\update-file.cs).
/// </remarks>
public sealed record PackedFiles(IReadOnlyList<PackedFile> Files)
{
    /// <summary>Today's list is about 200 KB.</summary>
    public const int MaxBytes = 4 * 1024 * 1024;
    private const string ZipFolder = "ClipForge/";
    private static readonly SearchValues<char> NotInNames = SearchValues.Create("\\:*?\"<>|");

    /// <exception cref="UpdateException">It isn't a file list, or a path in it leads out of the folder.</exception>
    public static PackedFiles Read(string json)
    {
        try
        {
            var list = JsonSerializer.Deserialize<PackedFiles>(json, UpdateManifest.Json);
            if (list is not null && list.Files.Count > 0 && list.Files.All(IsFine))
                return list;
        }
        catch (JsonException ex)
        {
            throw new UpdateException("The list of files in the update can't be read.", ex);
        }
        throw new UpdateException("The list of files in the update can't be used.");
    }

    public string Write() => JsonSerializer.Serialize(this, UpdateManifest.Json);

    private static bool IsFine(PackedFile file) =>
        file.Size >= 0 && file.Offset >= 0 && file.PackedSize >= 0 && file.Sha256.Length == 64
        && file.Path.Length > 0 && file.Path.AsSpan().IndexOfAny(NotInNames) < 0
        && file.Path.Split('/').All(part => part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' ')); // also refuses "." and ".."

    // ---- Making it -------------------------------------------------------------

    /// <summary>
    /// Makes the list from a portable zip. Every file is unpacked through its own entry once, so a wrong offset shows up when
    /// a release is made.
    /// </summary>
    /// <remarks>.NET's ZipArchive doesn't say where a file's bytes are, so this reads the zip's directory itself.</remarks>
    /// <exception cref="InvalidDataException">The zip isn't built the way package-portable.ps1 does it.</exception>
    public static PackedFiles FromZip(string path)
    {
        using var zip = File.OpenRead(path);
        // The directory's address is in the last record. The zip has no comment, so that's the last 22 bytes.
        var end = ReadAt(zip, zip.Length - 22, 22);
        if (U32(end, 0) != 0x06054b50)
            throw new InvalidDataException("The end of the zip isn't where it should be.");
        var count = U16(end, 10);
        long at = U32(end, 16);
        var files = new List<PackedFile>();
        for (var i = 0; i < count; i++)
        {
            var entry = ReadAt(zip, at, 46);
            if (U32(entry, 0) != 0x02014b50)
                throw new InvalidDataException("The directory of the zip can't be read.");
            var (method, packed, size, nameLength, header) = (U16(entry, 10), U32(entry, 20), U32(entry, 24), U16(entry, 28), U32(entry, 42));
            var name = Encoding.UTF8.GetString(ReadAt(zip, at + 46, nameLength));
            at += 46 + nameLength + U16(entry, 30) + U16(entry, 32);
            if (name.EndsWith('/'))
                continue; // a folder
            if (!name.StartsWith(ZipFolder, StringComparison.Ordinal) || method is not 0 and not 8 || packed == uint.MaxValue || size == uint.MaxValue)
                throw new InvalidDataException($"{name} is stored in a way ClipForge can't fetch by itself.");
            // The file's own header comes before its bytes, and can be longer than what the directory says about it.
            var local = ReadAt(zip, header, 30);
            var file = new PackedFile(name[ZipFolder.Length..], size, "", header + 30L + U16(local, 26) + U16(local, 28), packed, method == 8);
            files.Add(file with { Sha256 = HashOf(zip, file) });
        }
        return new PackedFiles(files);
    }

    private static string HashOf(FileStream zip, PackedFile file)
    {
        zip.Position = file.Offset;
        using var packed = new LimitedStream(zip, file.PackedSize);
        using var unpacked = file.IsCompressed ? new DeflateStream(packed, CompressionMode.Decompress) : (Stream)packed;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        long size = 0;
        int read;
        while ((read = unpacked.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            size += read;
        }
        return size == file.Size ? Convert.ToHexStringLower(hash.GetHashAndReset()) : throw new InvalidDataException($"{file.Path} has the wrong size in the zip.");
    }

    private static ushort U16(byte[] bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at));

    private static uint U32(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));

    private static byte[] ReadAt(FileStream stream, long position, int count)
    {
        var bytes = new byte[count];
        stream.Position = position;
        stream.ReadExactly(bytes);
        return bytes;
    }
}

/// <summary>The next bytes of another stream, and no more. Doesn't close that stream.</summary>
/// <param name="silenceLimit">See <see cref="FileTransfer.CopyWithProgressAsync"/>.</param>
internal sealed class LimitedStream(Stream inner, long length, Action<int>? onRead = null, TimeSpan? silenceLimit = null) : Stream
{
    private long _left = length;

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, (int)Math.Min(count, _left)));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _left == 0 ? 0 : Count(await FileTransfer.ReadAsync(inner, buffer[..(int)Math.Min(buffer.Length, _left)], silenceLimit, cancellationToken).ConfigureAwait(false));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Count(int read)
    {
        _left -= read;
        onRead?.Invoke(read);
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
