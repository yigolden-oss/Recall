using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

using Recall.Core;
using Recall.Embeddings;
using Recall.Search;
using Recall.Sqlite;

namespace Recall.Transfer;

internal sealed record ArchiveManifest(int FormatVersion, string Kind, int DatabaseVersion, string? Collection,
    Profile? ActiveModel, Profile[] Models, string? IndexFormat, string? IndexGeneration)
{
    public const int Version = 1;

    public void Validate(string expectedKind)
    {
        if (Kind != expectedKind)
        {
            throw new InvalidDataException($"Expected a {expectedKind} archive.");
        }
        if (FormatVersion != Version || DatabaseVersion != Store.SchemaVersion ||
            (IndexGeneration == null ? IndexFormat != null : IndexFormat != Corpus.Format || !Id.Valid("generation", IndexGeneration)))
        {
            throw new InvalidDataException("Unsupported Recall archive, database or index version.");
        }

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Profile package in Models)
        {
            if (package == null || !keys.Add(package.Key))
            {
                throw new InvalidDataException("Invalid or duplicate model in the archive manifest.");
            }
            ValidateProfile(package);
        }

        if (ActiveModel != null)
        {
            ValidateProfile(ActiveModel);
        }
        if (Kind == "collection")
        {
            if (Collection == null || IndexGeneration != null || Models.Any(p => p != ActiveModel))
            {
                throw new InvalidDataException("Invalid collection archive manifest.");
            }
        }
        else if (Collection != null || (ActiveModel != null && !Models.Contains(ActiveModel)))
        {
            throw new InvalidDataException("Workspace archive must include the selected model.");
        }
    }

    private static void ValidateProfile(Profile profile)
    {
        ModelKey.Parse(profile.Key);
        if (profile.Fingerprint.Length != 64 || !profile.Fingerprint.All(char.IsAsciiHexDigitLower))
        {
            throw new InvalidDataException("Invalid model fingerprint.");
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ArchiveManifest))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class ArchiveJson : JsonSerializerContext;

internal static class ArchiveFile
{
    private const int MaxMetadata = 8 * 1024 * 1024;
    private const string ManifestName = "manifest.json";
    private const string ChecksumsName = "checksums.json";
    private static readonly ArchiveJson Json = ArchiveJson.Default;

    public static void Write(string path, ArchiveManifest manifest, IEnumerable<(string Name, string File)> payload,
        Action<OperationProgress>? progress = null)
    {
        manifest.Validate(manifest.Kind);
        string target = Path.GetFullPath(path);
        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new IOException($"Output already exists: {target}");
        }

        string temp = Path.Combine(Path.GetDirectoryName(target)!, Id.New(".recall"));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        try
        {
            using (var file = new FileStream(temp, options))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                var sums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(manifest, Json.ArchiveManifest);
                WriteMetadata(archive, ManifestName, metadata);
                sums.Add(ManifestName, Convert.ToHexStringLower(SHA256.HashData(metadata)));
                progress?.Invoke(new("Preparing archive"));
                (string Name, string File)[] files = [.. payload];
                long total = files.Sum(item =>
                {
                    Manifest.CheckPath(item.File);
                    return new FileInfo(item.File).Length;
                });
                var transfer = new ByteProgress("Packing archive", total, progress);
                foreach ((string name, string source) in files)
                {
                    ValidateEntry(name, manifest);
                    Manifest.CheckPath(source);
                    using FileStream input = File.OpenRead(source);
                    using Stream output = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                    sums.Add(name, Copy(input, output, input.Length, transfer));
                }
                progress?.Invoke(new("Finalizing archive"));
                WriteMetadata(archive, ChecksumsName, JsonSerializer.SerializeToUtf8Bytes(sums, Json.DictionaryStringString));
            }
            File.Move(temp, target);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static void WriteMetadata(ZipArchive archive, string name, byte[] data)
    {
        if (data.Length > MaxMetadata)
        {
            throw new InvalidDataException("Archive metadata is too large.");
        }
        using Stream entry = archive.CreateEntry(name).Open();
        entry.Write(data);
    }

    // Extract only ordinary files into a new private directory. No archive
    // permissions, links, directory entries or paths are applied to the destination.
    public static ArchiveManifest Read(string path, string kind, Workspace stage, Action<OperationProgress>? progress = null)
    {
        progress?.Invoke(new("Validating archive"));
        using ZipArchive archive = ZipFile.OpenRead(path);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (archive.Entries.Any(e => !names.Add(e.FullName)) || archive.GetEntry("recall.db") == null)
        {
            throw new InvalidDataException("Duplicate archive entry or missing database.");
        }

        byte[] metadata = ReadMetadata(archive, ManifestName);
        ArchiveManifest manifest = JsonSerializer.Deserialize(metadata, Json.ArchiveManifest)
            ?? throw new InvalidDataException("Missing archive manifest.");
        manifest.Validate(kind);
        Dictionary<string, string> sums = JsonSerializer.Deserialize(ReadMetadata(archive, ChecksumsName), Json.DictionaryStringString)
            ?? throw new InvalidDataException("Missing archive checksums.");
        if (sums.Count != archive.Entries.Count - 1 || !sums.Remove(ManifestName, out string? digest) ||
            digest != Convert.ToHexStringLower(SHA256.HashData(metadata)))
        {
            throw new InvalidDataException("Incomplete archive or manifest checksum mismatch.");
        }

        long total = archive.Entries.Where(e => e.FullName is not (ManifestName or ChecksumsName)).Sum(e => e.Length);
        var transfer = new ByteProgress("Extracting archive", total, progress);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string name = entry.FullName;
            if (name is ManifestName or ChecksumsName)
            {
                continue;
            }

            ValidateEntry(name, manifest);
            if (!sums.Remove(name, out string? expected))
            {
                throw new InvalidDataException($"Missing checksum for {name}.");
            }
            string file = Path.Combine(stage.Home, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using Stream input = entry.Open();
            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            if (Copy(input, output, entry.Length, transfer) != expected)
            {
                throw new InvalidDataException($"Checksum mismatch for {name}.");
            }
        }
        return manifest;
    }

    private static byte[] ReadMetadata(ZipArchive archive, string name)
    {
        if (archive.GetEntry(name) is not { Length: <= MaxMetadata } entry)
        {
            throw new InvalidDataException($"Missing or oversized {name}.");
        }

        using Stream input = entry.Open();
        using var output = new MemoryStream();
        Copy(input, output, entry.Length);
        return output.ToArray();
    }

    private static string Copy(Stream input, Stream output, long remaining, ByteProgress? transfer = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            if ((remaining -= count) < 0)
            {
                throw new InvalidDataException("Archive entry exceeds its declared size.");
            }
            hash.AppendData(buffer, 0, count);
            output.Write(buffer, 0, count);
            transfer?.Advance(count);
        }
        if (remaining != 0)
        {
            throw new InvalidDataException("Truncated archive entry.");
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static bool IndexFile(string name) => name.StartsWith("seg_", StringComparison.Ordinal) ||
        name.StartsWith("segments_", StringComparison.Ordinal) || name.StartsWith("stats_", StringComparison.Ordinal);

    private static void ValidateEntry(string name, ArchiveManifest manifest)
    {
        string[] parts = name.Split('/');
        if (parts.All(p => p.Length is > 0 and <= 255 && char.IsAsciiLetterOrDigit(p[0]) && p[^1] != '.' &&
            p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')))
        {
            if (parts is ["recall.db"] ||
                (parts is ["indexes", var generation, var index] && generation == manifest.IndexGeneration && IndexFile(index)) ||
                (parts is ["models", var id, var revision, _] && manifest.Models.Any(m => m.Key == $"{id}@{revision}")))
            {
                return;
            }
        }

        throw new InvalidDataException("Unexpected or unsafe archive entry.");
    }
}
