using System.Security.Cryptography;
using System.Text;

namespace Recall.Core;

public sealed record Document(string CollectionId, string Collection, string DocumentId, string SourceId,
    string Path, string Title, int Revision, string Hash, string Processing, string SourceName);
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

public sealed class Ingestion(IStore store, IExtractor extractor, ITokenCounter? tokens = null, Action<OperationProgress>? progress = null)
{
    public static string Processing(string extraction, ITokenCounter? counter)
        => $"{extraction}:{Chunker.Version}:{(counter is null ? "estimate" : "e5")}";

    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    public Changes Add(Collection collection, string path, string? sourceName = null)
    {
        progress?.Invoke(new("Preparing documents"));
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

        string name = Path.GetFileName(path);
        sourceName = Source.ValidateName(sourceName ?? name);
        Source? source = collection.Sources.SingleOrDefault(s => s.Name == sourceName);
        if (source != null && source.Folder != folder)
        {
            throw new ArgumentException($"Source '{sourceName}' has a different type. Choose a different source name.");
        }

        source ??= new Source(Id.New("src"), sourceName, folder, null);
        Dictionary<string, Document> docs = Previous(collection, source);
        var result = new Changes();
        if (folder)
        {
            store.Register(collection.Id, source);
            Scan(collection, source, path, docs, result, false, false);
        }
        else
        {
            if (docs.Count != 0 && !docs.ContainsKey(name))
            {
                throw new ArgumentException($"Source '{sourceName}' already tracks another file. Choose a different source name.");
            }
            ImportSingle(collection, source, name, path, docs.GetValueOrDefault(name), result);
        }
        return result;
    }

    private Dictionary<string, Document> Previous(Collection collection, Source source)
        => store.Documents([collection.Id]).Where(d => d.SourceId == source.Id).ToDictionary(d => d.Path, Paths);

    public Changes Update(Collection collection, string path, string? sourceName = null, string? documentId = null)
    {
        progress?.Invoke(new("Preparing documents"));
        path = Full(path);
        string normalized = path.Replace(Path.DirectorySeparatorChar, '/');
        Document[] targets = [.. store.Documents([collection.Id]).Where(d =>
            (sourceName == null || d.SourceName == sourceName) &&
            (documentId != null ? d.DocumentId == documentId :
                normalized.EndsWith("/" + d.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))];
        if (targets.Length != 1)
        {
            throw new ArgumentException(targets.Length == 0 ? $"No matching document in '{collection.Name}'. Check the source or document ID." :
                "Several documents match. Specify --source <name> or --document-id <id>.");
        }

        return Update(collection, targets[0], path);
    }

    public Changes Update(Collection collection, Document document, string path)
    {
        Source source = collection.Sources.Single(s => s.Id == document.SourceId);
        if (!string.Equals(Path.GetExtension(document.Path), Path.GetExtension(path), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Choose a file with the same extension as the stored document.");
        }

        var result = new Changes();
        ImportSingle(collection, source, document.Path, Full(path), document, result);
        return result;
    }

    public Changes Sync(Collection collection, string path, bool dryRun, bool prune, string? sourceName = null,
        ICollection<FileDecision>? review = null, IReadOnlySet<string>? approvedRemovals = null)
    {
        progress?.Invoke(new("Preparing folder scan"));
        Source source = collection.Folder(sourceName);
        var result = new Changes { Review = review };
        Scan(collection, source, Full(path), Previous(collection, source), result, dryRun, prune, approvedRemovals);
        return result;
    }

    private void Scan(Collection collection, Source source, string root, Dictionary<string, Document> previous, Changes result,
        bool dryRun, bool prune, IReadOnlySet<string>? approvedRemovals = null)
    {
        const string Phase = "Scanning and extracting files";
        long files = 0;
        progress?.Invoke(new(Phase, files, null, ProgressUnit.Files));
        int failures = result.Failed;
        var directories = new Stack<DirectoryInfo>();
        directories.Push(new DirectoryInfo(root));
        while (directories.TryPop(out DirectoryInfo? directory))
        {
            try
            {
                foreach (FileSystemInfo? entry in directory.EnumerateFileSystemInfos().OrderBy(x => x.Name, Paths))
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        result.Fail(source, entry.FullName, new IOException("Skipped symbolic link. Pruning disabled for this source."));
                        progress?.Invoke(new(Phase, ++files, null, ProgressUnit.Files));
                        continue;
                    }
                    if (entry is DirectoryInfo child)
                    {
                        directories.Push(child);
                    }
                    else if (extractor.Supports(entry.Name))
                    {
                        string name = Relative(root, entry.FullName);
                        previous.Remove(name, out Document? doc);
                        Import(collection, source, name, entry.FullName, doc, result, dryRun);
                        progress?.Invoke(new(Phase, ++files, null, ProgressUnit.Files));
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                result.Fail(source, directory.FullName, e);
                progress?.Invoke(new(Phase, ++files, null, ProgressUnit.Files));
            }
        }
        progress?.Invoke(new(Phase, files, files, ProgressUnit.Files));
        bool complete = failures == result.Failed;
        if (!dryRun)
        {
            store.ScanStatus(source, complete ? "complete" : "incomplete");
        }

        if (!complete)
        {
            return;
        }

        string reconcile = prune && !dryRun ? "Pruning missing files" : "Reconciling files";
        long checkedFiles = 0;
        progress?.Invoke(new(reconcile, checkedFiles, previous.Count, ProgressUnit.Files));
        result.Missing += previous.Count;
        // The filesystem can change even while the database writer is locked.
        // Never widen an approved deletion set during the final scan.
        if (prune && approvedRemovals != null && previous.Values.Any(d => !approvedRemovals.Contains(d.DocumentId)))
        {
            result.Fail(source, root, new IOException("Missing files changed during sync. Review this folder again before pruning."));
            return;
        }
        foreach (Document doc in previous.Values)
        {
            result.Review?.Add(new(source.Id, Path.Combine(root, doc.Path), prune ? "removed" : "missing",
                doc.DocumentId, doc.Revision, doc.Hash, doc.Processing));
            if (prune)
            {
                if (!dryRun)
                {
                    store.RemoveDocument(collection.Id, doc.DocumentId);
                }
                result.Removed++;
            }
            progress?.Invoke(new(reconcile, ++checkedFiles, previous.Count, ProgressUnit.Files));
        }
    }

    private void ImportSingle(Collection collection, Source source, string name, string file, Document? old, Changes result)
    {
        const string Phase = "Reading and extracting file";
        progress?.Invoke(new(Phase, 0, 1, ProgressUnit.Files));
        Import(collection, source, name, file, old, result, false);
        progress?.Invoke(new(Phase, 1, 1, ProgressUnit.Files));
    }

    private void Import(Collection collection, Source source, string name, string file, Document? old, Changes result, bool dryRun)
    {
        try
        {
            Source.ValidatePath(name);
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
                Path.GetFileNameWithoutExtension(name), (old?.Revision ?? 0) + 1, hash, processing, source.Name);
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
