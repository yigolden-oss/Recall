namespace Recall.Core;

public sealed record Record(Document Document, Chunk Chunk, float[]? Vector = null);
public sealed record Replacement(string DocumentId, Record[] Records);
public sealed record Candidate(string ChunkId, double Score);
public sealed record Citation(string Collection, string DocumentId, string ChunkId, string Path, int Revision, string? Heading,
    int? Page, int? FirstLine, int? LastLine, int Start, int End, string Content, string SourceId)
{
    public static Citation From(Record record)
    {
        var d = record.Document;
        var p = record.Chunk.Passage;
        return new(d.Collection, d.DocumentId, record.Chunk.Id, d.Path, d.Revision, p.Heading, p.Page, p.FirstLine, p.LastLine,
            p.Start, p.End, p.Text, d.SourceId);
    }
}

public sealed record SearchResult(string Mode, Citation[] Results, string? Reason, bool Incomplete);

public interface IIndex
{
    bool Exists(string generation);
    IDisposable Pin(string generation);
    void Commit(string generation, IEnumerable<Replacement> changes, bool fresh, int expected);
    Candidate[] Keyword(string generation, string[] scope, string query, int take);
    void RetireExcept(string generation);
}

public sealed class Retrieval(IStore store, IIndex index)
{
    public SearchResult Search(string[] scope, string query, string? mode = null, int limit = 10)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 8192)
            throw new ArgumentException("Supply a query of 1–8192 characters.");
        if (limit is < 1 or > 1000)
            throw new ArgumentException("Limit must be between 1 and 1000.");
        if (mode is not (null or "keyword" or "semantic" or "hybrid"))
            throw new ArgumentException("Choose keyword, semantic or hybrid.");
        const string reason = "No embedding model selected. Install a package and run recall model use <id>@<revision>.";
        if (mode is "semantic" or "hybrid")
            throw new InvalidOperationException(reason);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var state = store.State();
            if (!index.Exists(state.Generation))
            {
                if (state != store.State())
                    continue;
                bool missing = state.Pending != 0 || store.ChunkCount() > 0;
                return new("keyword", [], missing ? "Index unavailable. Run recall collection reindex <name>." : mode == null ? reason : null, missing);
            }
            try
            {
                using var lease = index.Pin(state.Generation);
                if (store.State().Generation != state.Generation)
                    continue;
                var results = new List<Citation>();
                int take = Math.Max(50, limit);
                while (scope.Length > 0)
                {
                    var hits = index.Keyword(state.Generation, scope, query, take);
                    var valid = store.Citations(scope, hits.Select(x => x.ChunkId).ToArray()).ToDictionary(x => x.ChunkId);
                    results = hits.OrderByDescending(x => x.Score).ThenBy(x => x.ChunkId, StringComparer.Ordinal)
                        .DistinctBy(x => x.ChunkId).Where(x => valid.ContainsKey(x.ChunkId)).Take(limit).Select(x => valid[x.ChunkId]).ToList();
                    if (hits.Length < take || results.Count >= limit)
                        break;
                    take = checked(take * 2);
                }
                var after = store.State();
                if (after.Generation == state.Generation)
                    return new("keyword", [.. results], mode == null ? reason : null, after.Pending > 0);
            }
            catch (IOException) when (store.State().Generation != state.Generation)
            {
                // Publication retired this generation just before we acquired its lease.
            }
        }
        throw new IOException("Index changed repeatedly. Retry the query.");
    }
}
