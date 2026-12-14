#:project ../src/ClipForge.Core/ClipForge.Core.csproj
#:property PublishAot=false

// Signs updates. See docs/BUILD.md, "Updates".
//
//   dotnet run scripts/update-file.cs new-key <private key> <public key>
//   (also writes ClipForge-<version>-files.json next to the portable zip)
//   dotnet run scripts/update-file.cs sign <private key> <public key> <version> <portable zip> <changelog> <output>
//
// The private key decides what ClipForge will install on other people's PCs. It stays out of the repository and out of
// every package, and this is the only program that reads it.

using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using ClipForge.Core.Help;
using ClipForge.Core.Updates;

// Enough for someone who skipped a few versions, and small to download every day.
const int ReleasesInFile = 10;

try
{
    switch (args)
    {
        case ["new-key", var privatePath, var publicPath]:
            MakeKey(privatePath, publicPath);
            return 0;
        case ["sign", var privatePath, var publicPath, var version, var portable, var changelog, var output]:
            Sign(privatePath, publicPath, version, portable, changelog, output);
            return 0;
        default:
            Console.Error.WriteLine("See the top of scripts/update-file.cs for how to use this.");
            return 2;
    }
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or UpdateException or CryptographicException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static void MakeKey(string privatePath, string publicPath)
{
    // A second key would lock out everyone who has a ClipForge with the first one in it.
    if (File.Exists(privatePath) || File.Exists(publicPath))
        throw new IOException($"There's a key already ({privatePath} or {publicPath}). Nothing was changed.");
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(privatePath))!);
    using (File.Create(privatePath)) { }
    if (OperatingSystem.IsWindows())
    {
        // Only this Windows account, before there's anything in it to read.
        var access = new FileSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(privatePath).SetAccessControl(access);
    }
    File.WriteAllText(privatePath, key.ExportPkcs8PrivateKeyPem() + "\n");
    File.WriteAllText(publicPath, key.ExportSubjectPublicKeyInfoPem() + "\n");
}

static void Sign(string privatePath, string publicPath, string version, string portable, string changelogPath, string output)
{
    using var key = ECDsa.Create();
    key.ImportFromPem(File.ReadAllText(privatePath));
    var changelog = Changelog.Newest(File.ReadAllText(changelogPath), ReleasesInFile);
    if (Changelog.Parse(changelog).FirstOrDefault()?.VersionText != version)
        throw new UpdateException($"The newest release in CHANGELOG.md has to be {version}, as \"## {version} (year-month-day)\".");
    var list = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(portable))!, $"ClipForge-{version}-files.json");
    File.WriteAllText(list, PackedFiles.FromZip(portable).Write());
    PackedFiles.Read(File.ReadAllText(list)); // throws here if ClipForge wouldn't accept it
    var update = new UpdateManifest(UpdateManifest.ParseVersion(version), Describe(portable), changelog, Describe(list));
    var envelope = update.Sign(key);
    // The way ClipForge reads it, with the key that's built into ClipForge: a mix-up has to show up here, not at the users'.
    if (UpdateManifest.Read(envelope, File.ReadAllText(publicPath)) != update)
        throw new UpdateException("The signed file doesn't read back the same.");
    if (envelope.Length > UpdateManifest.MaxBytes / 2)
        throw new UpdateException("The file is getting too big for ClipForge to read. Shorten the changelog.");
    File.WriteAllText(output, envelope);
}

static UpdateFile Describe(string path)
{
    using var stream = File.OpenRead(path);
    return new UpdateFile(Path.GetFileName(path), stream.Length, Convert.ToHexStringLower(SHA256.HashData(stream)));
}
