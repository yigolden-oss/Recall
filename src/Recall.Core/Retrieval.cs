namespace Recall.Core;

public sealed record Record(Document Document, Chunk Chunk, float[]? Vector = null);
public sealed record Replacement(string DocumentId, Record[] Records);
public sealed record Candidate(string ChunkId, double Score);
public sealed record Citation(string Collection, string DocumentId, string ChunkId, string Path, int Revision, string? Heading,
    int? Page, int? FirstLine, int? LastLine, int Start, int End, string Content, string SourceId, string SourceName)
{
    public static Citation From(Record record)
    {
        Document d = record.Document;
        Passage p = record.Chunk.Passage;
        return new(d.Collection, d.DocumentId, record.Chunk.Id, d.Path, d.Revision, p.Heading, p.Page, p.FirstLine, p.LastLine,
            p.Start, p.End, p.Text, d.SourceId, d.SourceName);
    }
}

public sealed record SearchResult(string Mode, Citation[] Results, string? Reason, bool Incomplete);

public interface IIndex
{
    bool Exists(string generation);
    IDisposable Pin(string generation);
    void Commit(string generation, IEnumerable<Replacement> changes, bool fresh, int? expected);
    Candidate[] Keyword(string generation, string[] scope, string query, int take);
    Candidate[] Semantic(string generation, string[] scope, float[] vector, int take);
    void RetireExcept(string generation);
}

public sealed class Retrieval(IStore store, IIndex index, IModels? models = null)
{
    public bool IndexMissing => !index.Exists(store.State().Generation) && store.ChunkCount() > 0;

    public Collection[] Collections()
    {
        Collection[] collections = store.Collections();
        return IndexMissing
            ? [.. collections.Select(c => c.Documents > 0 ? c with { IndexStatus = "missing" } : c)]
            : collections;
    }

    public SearchResult Search(string[] scope, string query, string? mode = null, int limit = 10)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 8192)
        {
            throw new ArgumentException("Supply a query of 1–8192 characters.");
        }

        if (limit is < 1 or > 1000)
        {
            throw new ArgumentException("Limit must be between 1 and 1000.");
        }

        if (mode is not (null or "keyword" or "semantic" or "hybrid"))
        {
            throw new ArgumentException("Choose keyword, semantic or hybrid.");
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            IndexState state = store.State();
            try
            {
                bool exists = index.Exists(state.Generation);
                using IDisposable? lease = exists ? index.Pin(state.Generation) : null;
                if (state != store.State())
                {
                    continue;
                }

                bool missing = !exists && store.ChunkCount() > 0;
                SearchResult result = SearchGeneration(state, scope, query, mode, limit, exists, missing);
                IndexState after = store.State();
                if (after.Generation == state.Generation && after.Sequence == state.Sequence && after.Pending == state.Pending)
                {
                    return result;
                }
            }
            catch (IOException) when (store.State().Generation != state.Generation)
            {
                // Publication retired this generation just before we acquired its lease.
            }
        }
        throw new IOException("Index changed repeatedly. Retry the query.");
    }

    private SearchResult SearchGeneration(IndexState state, string[] scope, string query, string? requested, int limit, bool exists, bool missing)
    {
        bool incomplete = missing || state.Pending != 0;
        float[]? vector = null;
        float threshold = 0;
        string? reason = null;
        if (incomplete)
        {
            reason = "Indexing incomplete. Run recall collection reindex <name>.";
        }
        else if (requested != "keyword")
        {
            if (state.Profile == null)
            {
                reason = (state.Warning ?? "No embedding model selected.") + " Install a package and run recall model use <id>@<revision>.";
            }
            else
            {
                try
                {
                    IEncoder encoder = models?.Resolve(state.Profile) ?? throw new InvalidOperationException("Missing model provider.");
                    vector = encoder.Query(query);
                    threshold = encoder.MinimumSimilarity;
                }
                catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
                {
                    reason = $"{e.Message} Restore {state.Profile.Key} or run recall model use <id>@<revision>.";
                }
            }
        }
        if (vector == null && requested is "semantic" or "hybrid")
        {
            throw new InvalidOperationException(reason);
        }

        string mode = vector == null ? "keyword" : requested ?? "hybrid";
        if (scope.Length == 0 || !exists)
        {
            return new(mode, [], reason, incomplete);
        }

        int count = mode == "hybrid" ? Math.Max(50, limit) : limit;
        string[] words = mode == "semantic" ? [] : Eligible(scope, n => index.Keyword(state.Generation, scope, query, n), count);
        string[] vectors = vector == null ? [] : Eligible(scope, n => index.Semantic(state.Generation, scope, vector, n), count, threshold);
        IEnumerable<string> ranked = mode switch
        {
            "keyword" => words,
            "semantic" => vectors,
            _ => Fuse(words, vectors)
        };
        string[] ids = [.. ranked.Take(limit)];
        Dictionary<string, Citation> valid = store.Citations(scope, ids).ToDictionary(c => c.ChunkId);
        return new(mode, [.. ids.Where(valid.ContainsKey).Select(id => valid[id])], reason, incomplete || store.State().Pending > 0);
    }

    private string[] Eligible(string[] scope, Func<int, Candidate[]> retrieve, int count, double minimum = double.NegativeInfinity)
    {
        // Fetch through the entire boundary tie so IDs, not internal segment order,
        // decide which equal-scoring passages survive a rebuild.
        int take = count + 1;
        while (true)
        {
            Candidate[] hits = retrieve(take);
            Candidate[] ranked = [.. hits.Where(h => h.Score >= minimum).OrderByDescending(h => h.Score)
                .ThenBy(h => h.ChunkId, StringComparer.Ordinal).DistinctBy(h => h.ChunkId)];
            HashSet<string> valid = store.CurrentChunks(scope, [.. ranked.Select(x => x.ChunkId)]);
            Candidate[] selected = [.. ranked.Where(h => valid.Contains(h.ChunkId)).Take(count)];
            double tail = hits.Length == 0 ? double.NegativeInfinity : hits.Min(h => h.Score);
            if (hits.Length < take || tail < minimum || (selected.Length == count && selected[^1].Score > tail))
            {
                return [.. selected.Select(x => x.ChunkId)];
            }

            take = checked(take * 2);
        }
    }

    public static IEnumerable<string> Fuse(string[] keyword, string[] semantic)
    {
        var scores = new Dictionary<string, double>();
        foreach (string[]? path in new[] { keyword, semantic })
        {
            for (int i = 0; i < path.Length; i++)
            {
                scores[path[i]] = scores.GetValueOrDefault(path[i]) + 1d / (60 + i + 1);
            }
        }

        return scores.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key);
    }
}
