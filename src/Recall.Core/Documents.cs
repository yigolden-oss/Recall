using System.Security.Cryptography;
using System.Text;

namespace Recall.Core;

public sealed record Document(string CollectionId, string Collection, string DocumentId, string SourceId,
    string Path, string Title, int Revision, string Hash, string Processing);
public sealed record Stored(Document Document, Extracted Content);
public sealed record Chunk(string Id, int Ordinal, Passage Passage)
{
    public static Chunk[] Create(Document document, Extracted content, ITokenCounter? tokens)
        => [.. Chunker.Split(content, tokens).Select((p, i) =>
        {
            string key = FormattableString.Invariant($"{document.DocumentId}:{document.Revision}:{i}:{p.Start}:{p.End}");
            string id = "chunk_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
            return new Chunk(id, i, p);
        })];
}

public sealed record FileDecision(string SourceId, string Path, string Action, string? DocumentId = null,
    int? Revision = null, string? Hash = null, string? Processing = null, string? Error = null);

public sealed class Changes
{
    public int Added { get; internal set; }
    public int Updated { get; internal set; }
    public int Missing { get; internal set; }
    public int Removed { get; internal set; }
    public int Unchanged { get; internal set; }
    public int Failed { get; internal set; }
    public List<string> Diagnostics { get; } = [];

    // Opt in only for review. Normal CLI imports do not retain a second path list.
    internal ICollection<FileDecision>? Review { get; init; }

    internal void Fail(Source source, string path, Exception error)
    {
        Failed++;
        Diagnostics.Add($"{path}: {error.Message}");
        Review?.Add(new(source.Id, path, "failed", Error: error.Message));
    }
}

public sealed class Ingestion(IStore store, IExtractor extractor, ITokenCounter? tokens = null, Action<Changes>? progress = null)
{
    public static string Processing(string extraction, ITokenCounter? counter)
        => $"{extraction}:{Chunker.Version}:{(counter is null ? "estimate" : "e5")}";

    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    public Changes Add(Collection collection, string path)
    {
        path = Full(path);
        bool folder = Directory.Exists(path);
        if (!folder && !File.Exists(path))
        {
            throw new FileNotFoundException($"File or directory not found: {path}");
        }

        if (!folder && !extractor.Supports(path))
        {
            throw new ArgumentException($"Unsupported document: {path}");
        }

        Source? source = collection.Sources.FirstOrDefault(s => Paths.Equals(s.Root, path));
        if (source != null && source.Folder != folder)
        {
            throw new ArgumentException("Source type changed. Check the registered path.");
        }

        source ??= new Source(Id.New("src"), path, folder, null);
        var docs = store.Documents([collection.Id]).Where(d => d.SourceId == source.Id).ToDictionary(d => d.Path, Paths);
        var result = new Changes();
        if (folder)
        {
            store.Register(collection.Id, source);
            Scan(collection, source, docs, result, false, false);
        }
        else
        {
            string name = Path.GetFileName(path);
            Import(collection, source, name, path, docs.GetValueOrDefault(name), result, false);
        }
        return result;
    }

    public Changes Update(Collection collection, string path)
    {
        path = Full(path);
        Document[] docs = store.Documents([collection.Id]);
        IEnumerable<(Source Source, Document Doc)> targets = from s in collection.Sources
                                                             join d in docs on s.Id equals d.SourceId
                                                             where Paths.Equals(s.Folder ? Path.Combine(s.Root, d.Path) : s.Root, path)
                                                             select (Source: s, Doc: d);
        var result = new Changes();
        if (!targets.Any())
        {
            throw new ArgumentException($"Path is not tracked in '{collection.Name}': {path}");
        }

        foreach ((Source Source, Document Doc) target in targets)
        {
            Import(collection, target.Source, target.Doc.Path, path, target.Doc, result, false);
        }

        return result;
    }

    public Changes Update(Collection collection, Document document)
    {
        Source source = collection.Sources.Single(s => s.Id == document.SourceId);
        string path = source.Folder ? Path.Combine(source.Root, document.Path) : source.Root;
        var result = new Changes();
        Import(collection, source, document.Path, path, document, result, false);
        return result;
    }

    public Changes Sync(Collection collection, bool dryRun, bool prune, ICollection<FileDecision>? review = null,
        IReadOnlySet<string>? approvedRemovals = null)
    {
        var result = new Changes { Review = review };
        ILookup<string, Document> documents = store.Documents([collection.Id]).ToLookup(d => d.SourceId);
        foreach (Source? source in collection.Sources.Where(s => s.Folder))
        {
            Scan(collection, source, documents[source.Id].ToDictionary(d => d.Path, Paths), result, dryRun, prune, approvedRemovals);
        }

        return result;
    }

    private void Scan(Collection collection, Source source, Dictionary<string, Document> previous, Changes result, bool dryRun, bool prune,
        IReadOnlySet<string>? approvedRemovals = null)
    {
        int failures = result.Failed;
        var directories = new Stack<DirectoryInfo>();
        directories.Push(new DirectoryInfo(source.Root));
        while (directories.TryPop(out DirectoryInfo? directory))
        {
            try
            {
                foreach (FileSystemInfo? entry in directory.EnumerateFileSystemInfos().OrderBy(x => x.Name, Paths))
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        result.Fail(source, entry.FullName, new IOException("Skipped symbolic link. Pruning disabled for this source."));
                        continue;
                    }
                    if (entry is DirectoryInfo child)
                    {
                        directories.Push(child);
                    }
                    else if (extractor.Supports(entry.Name))
                    {
                        string name = Relative(source.Root, entry.FullName);
                        previous.Remove(name, out Document? doc);
                        Import(collection, source, name, entry.FullName, doc, result, dryRun);
                        progress?.Invoke(result);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                result.Fail(source, directory.FullName, e);
            }
        }
        bool complete = failures == result.Failed;
        if (!dryRun)
        {
            store.ScanStatus(source, complete ? "complete" : "incomplete");
        }

        if (!complete)
        {
            return;
        }

        result.Missing += previous.Count;
        // The filesystem can change even while the database writer is locked.
        // Never widen an approved deletion set during the final scan.
        if (prune && approvedRemovals != null && previous.Values.Any(d => !approvedRemovals.Contains(d.DocumentId)))
        {
            result.Fail(source, source.Root, new IOException("Missing files changed during sync. Review this folder again before pruning."));
            return;
        }
        foreach (Document doc in previous.Values)
        {
            result.Review?.Add(new(source.Id, Path.Combine(source.Root, doc.Path), prune ? "removed" : "missing",
                doc.DocumentId, doc.Revision, doc.Hash, doc.Processing));
            if (prune)
            {
                if (!dryRun)
                {
                    store.RemoveDocument(collection.Id, doc.DocumentId);
                }
                result.Removed++;
            }
        }
    }

    private void Import(Collection collection, Source source, string name, string file, Document? old, Changes result, bool dryRun)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(file);
            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            string processing = Processing(extractor.Version, tokens);
            if (old?.Hash == hash && old.Processing == processing)
            {
                result.Unchanged++;
                result.Review?.Add(new(source.Id, file, "unchanged", old.DocumentId, old.Revision, hash, processing));
                return;
            }
            Extracted extracted = extractor.Read(name, bytes);
            foreach (Section? section in extracted.Sections.Where(s => s.Page.HasValue && s.Start == s.End))
            {
                result.Diagnostics.Add($"{file}: page {section.Page} has no extractable text.");
            }

            var document = new Document(collection.Id, collection.Name, old?.DocumentId ?? Id.New("doc"), source.Id, name,
                Path.GetFileNameWithoutExtension(name), (old?.Revision ?? 0) + 1, hash, processing);
            Chunk[] chunks = Chunk.Create(document, extracted, tokens);
            if (!dryRun)
            {
                store.Save(source, new Stored(document, extracted), chunks);
            }

            result.Review?.Add(new(source.Id, file, old == null ? "added" : "updated", old?.DocumentId,
                document.Revision, hash, processing));
            if (old is null)
            {
                result.Added++;
            }
            else
            {
                result.Updated++;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
        {
            result.Fail(source, file, e);
        }
    }
}
