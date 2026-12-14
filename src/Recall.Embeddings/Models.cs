using System.Security.Cryptography;
using System.Text.Json;
using Recall.Core;

namespace Recall.Embeddings;

public sealed record Package(string Key, string Source, string Directory, Manifest? Manifest, string? Error)
{
    public Profile Profile => Manifest?.Profile ?? throw new InvalidOperationException(Error);
}

public sealed record ModelInfo(string Key, string Source, string? Directory, int? Dimensions, string? Fingerprint, bool Compatible,
    string Validation, bool Active, string IndexStatus, Manifest? Manifest);

public sealed partial class Models(Workspace home, string? bundledRoot = null) : IModels, IDisposable
{
    private readonly string bundled = bundledRoot ?? Workspace.BundledModels;
    private readonly Dictionary<string, (long Size, DateTime Modified, string Hash)> digests = [];
    private E5? current;

    private string Digest(string path)
    {
        var file = new FileInfo(path);
        if (digests.TryGetValue(path, out var entry) && entry.Size == file.Length && entry.Modified == file.LastWriteTimeUtc)
            return entry.Hash;
        using var stream = File.OpenRead(path);
        string hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        digests[path] = (file.Length, file.LastWriteTimeUtc, hash);
        return hash;
    }

    private IEnumerable<Package> Inspect(string root, string source, string? key)
    {
        if (!Directory.Exists(root))
            yield break;
        Manifest.CheckPath(root);
        foreach (var model in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            string id = Path.GetFileName(model);
            if (!ModelKey.Safe(id) || (File.GetAttributes(model) & FileAttributes.ReparsePoint) != 0)
                continue;
            foreach (var folder in Directory.EnumerateDirectories(model).Order(StringComparer.Ordinal))
            {
                var expected = $"{id}@{Path.GetFileName(folder)}";
                if (key != null && key != expected)
                    continue;
                Manifest? manifest = null;
                string? error = null;
                try
                {
                    manifest = Manifest.Read(folder);
                    if (manifest.Key != expected)
                        throw new InvalidDataException("Model ID or revision does not match its directory.");
                    manifest.Verify(folder, Digest);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    error = e.Message;
                }
                yield return new Package(expected, source, folder, manifest, error);
            }
        }
    }

    public IEnumerable<Package> Discover(string? key = null)
    {
        foreach (var group in Inspect(bundled, "bundled", key).Concat(Inspect(home.Models, "user", key)).GroupBy(p => p.Key))
        {
            bool conflict = group.Where(p => p.Error == null).Select(p => p.Profile.Fingerprint).Distinct().Skip(1).Any();
            foreach (var package in group)
                yield return conflict ? package with { Error = "Conflicting packages. Install different contents under distinct revisions." } : package;
        }
    }

    public ModelInfo[] List(IndexState state, string? key = null)
    {
        if (key != null)
            ModelKey.Parse(key);
        var list = new List<ModelInfo>();
        string indexStatus = state.Pending == 0 ? "ready" : $"{state.Pending} pending";
        foreach (var p in Discover(key))
        {
            bool active = p.Error == null && p.Profile == state.Profile;
            list.Add(new(p.Key, p.Source, p.Directory, p.Manifest?.Dimensions, p.Manifest?.Profile.Fingerprint,
                p.Error == null, p.Error ?? "manifest and digests verified", active, active ? indexStatus : "inactive", p.Manifest));
        }
        if (state.Profile is { } profile && (key == null || profile.Key == key) && !list.Any(p => p.Active))
            list.Add(new(profile.Key, "missing", null, 384, profile.Fingerprint, false, "Restore the exact active package.",
                true, "unavailable", null));
        if (key != null && list.Count == 0)
            throw new ArgumentException($"Unknown model '{key}'. Run recall model list.");
        return [.. list];
    }

    public Package Find(string key)
    {
        ModelKey.Parse(key);
        var copies = Discover(key).ToArray();
        return copies.FirstOrDefault(p => p.Error == null) ??
            throw new InvalidOperationException(copies.FirstOrDefault()?.Error ?? $"Model {key} is not installed.");
    }

    public (Profile?, string?) Initial()
    {
        string file = Path.Combine(bundled, "default.json");
        if (!File.Exists(file))
            return default;
        try
        {
            Manifest.CheckPath(file);
            var key = JsonSerializer.Deserialize(File.ReadAllBytes(file), ModelJson.Default.ModelKey)
                ?? throw new InvalidDataException("Missing default key.");
            var package = Find(key.Key);
            if (package.Source != "bundled")
                throw new InvalidDataException("The default must be bundled.");
            return (package.Profile, null);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return (null, $"Bundled default unavailable: {e.Message}");
        }
    }

    public IEncoder Resolve(Profile profile)
    {
        var package = Find(profile.Key);
        if (package.Profile != profile)
            throw new InvalidOperationException($"Fingerprint changed for {profile.Key}. Restore the exact package.");
        if (current?.Profile != profile)
        {
            var next = new E5(package.Directory, package.Manifest!);
            current?.Dispose();
            current = next;
        }
        return current;
    }

    public void Dispose() => current?.Dispose();
}
