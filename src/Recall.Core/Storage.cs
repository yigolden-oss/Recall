namespace Recall.Core;

public sealed record Source(string Id, string Root, bool Folder, string? ScanStatus);
public sealed record Collection(string Id, string Name, int Documents, int Pending, Source[] Sources)
{
    public string IndexStatus { get; init; } = Pending == 0 ? "ready" : "pending";
}
public sealed record Profile(string Key, string Fingerprint);
public sealed record IndexState(string Generation, long Sequence, Profile? Profile, int Pending, string? Warning);
public sealed record Operation(long Sequence, string CollectionId, string DocumentId, int Revision, bool Delete);

public static class Id
{
    public static string New(string type) => $"{type}_{Guid.NewGuid():N}";
}

public sealed class RevisionChangedException : InvalidOperationException;

public interface IStore
{
    Collection[] Collections();
    void Create(string name);
    void Remove(Collection collection);
    IndexState State();
    Operation[] Pending();
    Record[] Records(string documentId);
    HashSet<string> CurrentChunks(string[] scope, string[] ids);
    Citation[] Citations(string[] scope, string[] chunks);
    int ChunkCount();
    DocumentRange? Range(string[] scope, string id, int offset, int length, int? expectedRevision = null);
    Citation[] Neighbors(string[] scope, string id, int count);
    void Acknowledge(long sequence);
    Stored Load(string documentId);
    void BeginStage();
    void Stage(Document document, Chunk[] chunks);
    Record[] StagedRecords(string documentId);
    int StagedCount();
    void Publish(string generation, Profile? activate = null);
    void Register(string collectionId, Source source);
    void ScanStatus(Source source, string status);
    Document[] Documents(string[] scope, int offset = 0, int limit = int.MaxValue);
    void Save(Source source, Stored stored, Chunk[] chunks);
    void RemoveDocument(string collectionId, string id);
}

public static class Collections
{
    public static Collection Require(this IStore store, string name) => store.Collections().Require(name);

    public static Collection Require(this IEnumerable<Collection> collections, string name)
        => collections.SingleOrDefault(x => x.Name == name) ?? throw new ArgumentException($"Unknown collection '{name}'.");

    public static void ValidateName(this IStore store, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Any(char.IsControl))
        {
            throw new ArgumentException("Provide a nonempty collection name without surrounding whitespace or control characters.");
        }

        if (store.Collections().Any(x => x.Name == name))
        {
            throw new ArgumentException($"Collection '{name}' already exists.");
        }
    }

    public static Collection CreateCollection(this IStore store, string name)
    {
        store.ValidateName(name);
        store.Create(name);
        return store.Require(name);
    }
}
