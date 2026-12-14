namespace Recall.Core;

public sealed record DocumentPage(Document[] Documents, int? NextOffset);
public sealed record DocumentRange(Document Document, int Offset, int Length, int TotalLength, string Content);
public sealed record Context(Citation Chunk, Citation[] Before, Citation[] After);
public sealed record CollectionSummary(string Id, string Name, int Documents, int Pending, string IndexStatus);

public sealed class Session
{
    private readonly IStore _store;
    private readonly Retrieval _retrieval;
    private readonly Dictionary<string, string> _allowed;

    public Session(IStore store, Retrieval retrieval, string[] names, bool all)
    {
        if (all == (names.Length > 0))
        {
            throw new ArgumentException("Specify --collection <name> (repeatable) or --all, exclusively.");
        }

        _store = store;
        _retrieval = retrieval;
        Collection[] current = _store.Collections();
        _allowed = current.Where(c => all || names.Contains(c.Name)).ToDictionary(c => c.Name, c => c.Id);
        if (names.Any(name => !_allowed.ContainsKey(name)))
        {
            throw new ArgumentException("Unknown collection in MCP scope.");
        }
    }

    public CollectionSummary[] Collections() => [.. _retrieval.Collections().Where(c => _allowed.GetValueOrDefault(c.Name) == c.Id)
        .Select(c => new CollectionSummary(c.Id, c.Name, c.Documents, c.Pending, c.IndexStatus))];

    private string[] Scope(string[]? names)
    {
        if (names == null)
        {
            return [.. _allowed.Values];
        }

        if (names.Length == 0 || names.Any(n => string.IsNullOrWhiteSpace(n) || !_allowed.ContainsKey(n)))
        {
            throw new ArgumentException("Collections must be a nonempty subset of the session scope.");
        }

        return [.. names.Distinct().Select(n => _allowed[n])];
    }

    public DocumentPage Documents(string[]? collections, int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 100)
        {
            throw new ArgumentException("Use a nonnegative offset and a page size of 1–100.");
        }

        Document[] docs = _store.Documents(Scope(collections), offset, limit + 1);
        return new([.. docs.Take(limit)], docs.Length > limit ? offset + limit : null);
    }

    public SearchResult Search(string[]? collections, string query, string? mode, int limit)
        => _retrieval.Search(Scope(collections), query, mode, limit);

    public DocumentRange Document(string id, int offset, int length)
    {
        if (offset < 0 || length is < 1 or > 32768)
        {
            throw new ArgumentException("Use a nonnegative offset and length of 1–32768.");
        }

        return _store.Range(Scope(null), id, offset, length) ?? throw new ArgumentException("Document not found.");
    }

    public Context Chunk(string id, int neighbors)
    {
        if (neighbors is < 0 or > 10)
        {
            throw new ArgumentException("Neighbors must be between 0 and 10.");
        }

        Citation[] citations = _store.Neighbors(Scope(null), id, neighbors);
        int i = Array.FindIndex(citations, c => c.ChunkId == id);
        if (i < 0)
        {
            throw new ArgumentException("Chunk not found.");
        }

        return new(citations[i], citations[..i], citations[(i + 1)..]);
    }
}
