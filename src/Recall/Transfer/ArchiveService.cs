using Recall.Core;
using Recall.Embeddings;
using Recall.Search;
using Recall.Sqlite;

namespace Recall.Transfer;

internal sealed record TransferResult(string Kind, string Archive, string? Collection, int Collections, int Documents, string[] Models);

internal static class ArchiveService
{
    public static TransferResult Export(Workspace home, string path, string? collection, bool includeModels, Action<OperationProgress>? progress = null)
    {
        progress?.Invoke(new("Opening workspace for export"));
        if (!File.Exists(home.Database))
        {
            throw new InvalidOperationException("No workspace to export. Check RECALL_HOME.");
        }
        using IDisposable writer = home.LockWriter();
        using var origin = new Store(home, false);
        using var models = new Models(home);
        string? scope = collection == null ? null : origin.Require(collection).Id;
        IndexState state = origin.State();
        progress?.Invoke(new("Checking model packages"));
        Package[] packages = Packages(models, state.Profile, collection == null, includeModels);
        DirectoryInfo temp = Staging(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            var stage = new Workspace(temp.FullName);
            Workspace indexHome = home;
            string? generation = null;
            Collection[] items;
            progress?.Invoke(new("Creating database snapshot"));
            using (var snapshot = new Store(stage, true))
            {
                snapshot.CopySnapshot(origin, scope);
                progress?.Invoke(new("Validating snapshot"));
                snapshot.ValidateSnapshot();
                items = snapshot.Collections();
                if (collection == null && snapshot.ChunkCount() > 0)
                {
                    // An interrupted write should not force the owner to change
                    // their workspace just to take a consistent snapshot.
                    if (state.Pending != 0 || !new Corpus(home).Exists(state.Generation))
                    {
                        indexHome = stage;
                        new Indexing(snapshot, new Corpus(stage), models, progress).Rebuild();
                    }
                    progress?.Invoke(new("Verifying shared index"));
                    generation = snapshot.State().Generation;
                    new Corpus(indexHome).Verify(generation, snapshot.ChunkCount());
                }
            }

            var manifest = new ArchiveManifest(ArchiveManifest.Version, collection == null ? "workspace" : "collection",
                Store.SchemaVersion, collection, state.Profile, [.. packages.Select(p => p.Profile)],
                generation == null ? null : Corpus.Format, generation);
            ArchiveFile.Write(path, manifest, Files(stage, indexHome, generation, packages), progress);
            return Result(manifest, path, collection, items);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private static Package[] Packages(Models models, Profile? active, bool workspace, bool includeModels)
    {
        var packages = new Dictionary<string, Package>();
        if (workspace)
        {
            foreach (Package package in models.Discover().Where(p => p.Source == "user"))
            {
                if (package.Error != null)
                {
                    throw new InvalidDataException($"Cannot export {package.Key}. {package.Error}");
                }
                packages.Add(package.Key, package);
            }
        }
        if ((workspace || includeModels) && active != null)
        {
            Package package = models.Find(active.Key);
            if (package.Profile != active)
            {
                throw new InvalidDataException($"Restore the exact active model {active.Key} before exporting.");
            }
            packages.TryAdd(active.Key, package);
        }
        return [.. packages.Values];
    }

    private static IEnumerable<(string, string)> Files(Workspace stage, Workspace indexHome, string? generation, Package[] packages)
    {
        yield return ("recall.db", stage.Database);
        if (generation != null)
        {
            string folder = Path.Combine(indexHome.Indexes, generation);
            Manifest.CheckPath(indexHome.Indexes);
            Manifest.CheckPath(folder);
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                string name = Path.GetFileName(file);
                if (ArchiveFile.IndexFile(name))
                {
                    yield return ($"indexes/{generation}/{name}", file);
                }
            }
        }
        foreach (Package package in packages)
        {
            Manifest model = package.Manifest!;
            foreach (string name in PackageFiles(model))
            {
                string file = Manifest.FileIn(package.Directory, name);
                if (name == "LICENSE" && new FileInfo(file).Length == 0)
                {
                    throw new InvalidDataException($"Missing model license for {model.Key}.");
                }
                yield return ($"models/{model.Id}/{model.Revision}/{name}", file);
            }
        }
    }

    private static string[] PackageFiles(Manifest model) => ["manifest.json", model.Graph, model.Tokenizer, "LICENSE"];

    public static TransferResult Import(Workspace home, string path, string kind, string? name, Action<OperationProgress>? progress = null)
    {
        string root = Path.TrimEndingDirectorySeparator(home.Home);
        DirectoryInfo temp = Staging(Directory.Exists(root) ? root : Path.GetDirectoryName(root)!);
        try
        {
            var stage = new Workspace(temp.FullName);
            ArchiveManifest manifest = ArchiveFile.Read(path, kind, stage, progress);
            progress?.Invoke(new("Validating snapshot"));
            using var snapshot = new Store(stage, false, snapshot: true);
            snapshot.ValidateSnapshot();
            Collection[] items = snapshot.Collections();
            if (snapshot.State().Profile != manifest.ActiveModel ||
                (kind == "collection" && (items.Length != 1 || items[0].Name != manifest.Collection)))
            {
                throw new InvalidDataException("The database does not match the archive manifest.");
            }

            if (kind == "workspace")
            {
                progress?.Invoke(new("Verifying shared index"));
                VerifyIndex(snapshot, manifest.IndexGeneration);
            }
            progress?.Invoke(new("Checking model packages"));
            Package[] packages = VerifyPackages(stage, manifest.Models);
            name ??= manifest.Collection;
            using IDisposable writer = home.LockWriter();
            using var models = new Models(home);
            using (var existing = new Store(home, false))
            {
                if (name != null)
                {
                    existing.ValidateName(name);
                }
                else if (existing.Collections().Length != 0 || existing.State().Pending != 0 || existing.State().Profile != null ||
                    HasFiles(home.Models) || HasFiles(home.Indexes))
                {
                    throw new InvalidOperationException("Workspace is populated. Set RECALL_HOME to an empty directory or import a collection instead.");
                }
            }
            Package[] missing = MissingPackages(models, packages);
            using var target = new Store(home, true, name == null ? null : models.Initial);
            Install(target, models, missing, snapshot, name, manifest.IndexGeneration, progress);
            if (name != null)
            {
                try
                {
                    Program.Drain(target, models, progress);
                }
                catch (Exception error)
                {
                    throw new InvalidOperationException($"Collection saved, but local indexing failed. {error.Message}", error);
                }
            }
            return Result(manifest, path, name, items);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    // A model may be larger than the system temporary filesystem. Keep
    // private scratch data on the volume receiving the archive or workspace.
    private static DirectoryInfo Staging(string root)
    {
        string path = Path.Combine(root, Id.New(".recall"));
        return OperatingSystem.IsWindows() ? Directory.CreateDirectory(path) :
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static bool HasFiles(string path) => Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();

    private static void VerifyIndex(Store snapshot, string? generation)
    {
        if (generation == null)
        {
            if (snapshot.ChunkCount() > 0)
            {
                throw new InvalidDataException("Workspace archive is missing its search index.");
            }
            return;
        }

        string directory = Path.Combine(snapshot.Home.Indexes, generation);
        if (generation != snapshot.State().Generation || !Directory.Exists(directory))
        {
            throw new InvalidDataException("Index generation does not match the database.");
        }
        File.Create(Path.Combine(directory, "lease")).Dispose();
        var corpus = new Corpus(snapshot.Home);
        if (!corpus.Exists(generation))
        {
            throw new InvalidDataException("Incomplete search index.");
        }
        corpus.Verify(generation, snapshot.ChunkCount());
    }

    private static Package[] VerifyPackages(Workspace stage, Profile[] expected)
    {
        using var models = new Models(stage);
        Package[] packages = [.. models.UserPackages()];
        if (packages.Length != expected.Length)
        {
            throw new InvalidDataException("Incomplete model packages.");
        }
        foreach (Package package in packages)
        {
            if (package.Error != null || !expected.Contains(package.Profile) ||
                !PackageFiles(package.Manifest!).ToHashSet().SetEquals(Directory.EnumerateFiles(package.Directory).Select(f => Path.GetFileName(f))) ||
                new FileInfo(Path.Combine(package.Directory, "LICENSE")).Length == 0)
            {
                throw new InvalidDataException($"Invalid model package or fingerprint for {package.Key}.");
            }
        }
        return packages;
    }

    private static Package[] MissingPackages(Models models, Package[] packages)
    {
        var missing = new List<Package>();
        foreach (Package package in packages)
        {
            Package[] existing = [.. models.Discover(package.Key)];
            if (existing.Any(p => p.Error != null || p.Profile != package.Profile))
            {
                throw new InvalidDataException($"Conflicting model revision {package.Key}.");
            }
            if (existing.Length == 0)
            {
                missing.Add(package);
            }
        }
        return [.. missing];
    }

    // Publish the database transaction last. If validation or installation fails,
    // remove only the new packages and index files created by this import.
    private static void Install(Store target, Models models, Package[] missing, Store snapshot, string? name, string? generation, Action<OperationProgress>? progress)
    {
        var installed = new List<Package>();
        string? index = null;
        try
        {
            foreach (Package package in missing)
            {
                installed.Add(models.Install(package.Directory, progress));
            }

            if (name != null)
            {
                progress?.Invoke(new("Restoring collection"));
                IEncoder? tokens = target.State().Profile is { } profile ? models.Resolve(profile) : null;
                target.ImportCollection(snapshot, name, tokens);
                return;
            }

            progress?.Invoke(new("Restoring workspace"));
            if (generation != null)
            {
                Directory.CreateDirectory(target.Home.Indexes);
                Manifest.CheckPath(target.Home.Indexes);
                string destination = Path.Combine(target.Home.Indexes, generation);
                Directory.Move(Path.Combine(snapshot.Home.Indexes, generation), destination);
                index = destination;
            }
            target.CopySnapshot(snapshot);
        }
        catch
        {
            if (index != null)
            {
                Directory.Delete(index, true);
            }
            foreach (Package package in installed)
            {
                models.Remove(package.Key, null);
            }
            throw;
        }
    }

    private static TransferResult Result(ArchiveManifest manifest, string path, string? name, Collection[] items)
        => new(manifest.Kind, Path.GetFullPath(path), name, items.Length, items.Sum(c => c.Documents),
            [.. manifest.Models.Select(p => p.Key)]);
}
