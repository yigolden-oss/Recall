namespace Recall.Core;

public sealed class Indexing(IStore store, IIndex index, IModels? models = null, Action<int, int>? progress = null)
{
    private IEncoder? Encoder(Profile? profile) => profile == null ? null :
        (models ?? throw new InvalidOperationException("Missing local model provider.")).Resolve(profile);

    public void Drain()
    {
        IndexState state = store.State();
        // A lost generation can have no pending operations. An empty new
        // database, on the other hand, needs no index until its first import.
        if (!index.Exists(state.Generation))
        {
            if (state.Pending > 0 || store.ChunkCount() > 0)
            {
                Rebuild();
            }
            return;
        }
        if (state.Pending == 0)
        {
            return;
        }
        Operation[] pending = store.Pending();
        // Earlier operations for the same ID are superseded by its current SQLite revision.
        Operation[] latest = [.. pending.Reverse().DistinctBy(op => op.DocumentId).Reverse()];
        IEncoder? encoder = latest.All(op => op.Delete) ? null : Encoder(state.Profile);
        // Bound memory even when importing a second large folder. Keep the queue
        // intact until every batch commits and total coverage has been verified.
        int completed = 0;
        progress?.Invoke(0, latest.Length);
        foreach (Operation[] batch in latest.Chunk(128))
        {
            IEnumerable<Replacement> changes = batch.Select(op => new Replacement(op.DocumentId, op.Delete ? [] : store.Records(op.DocumentId)));
            int? expected = batch[^1] == latest[^1] ? store.ChunkCount() : null;
            index.Commit(state.Generation, Embed(changes, encoder), false, expected);
            completed += batch.Length;
            progress?.Invoke(completed, latest.Length);
        }
        store.Acknowledge(pending[^1].Sequence);
    }

    public void Rebuild(Profile? activate = null)
    {
        Profile? profile = activate ?? store.State().Profile;
        IEncoder? encoder = Encoder(profile);
        Document[] docs = store.Documents([.. store.Collections().Select(c => c.Id)]);
        bool stage = activate != null;
        if (stage)
        {
            // Check the actual graph even on an empty database.
            encoder!.Query("Recall activation check");
            store.BeginStage();
            foreach (Document document in docs)
            {
                Stored stored = store.Load(document.DocumentId);
                string version = Ingestion.Processing(document.Processing.Split(':')[0], encoder);
                store.Stage(document with { Processing = version }, Chunk.Create(document, stored.Content, encoder));
            }
        }
        IEnumerable<Replacement> changes = docs.Select(d => new Replacement(d.DocumentId, stage
            ? store.StagedRecords(d.DocumentId) : store.Records(d.DocumentId)));
        string generation = Id.New("generation");
        try
        {
            IEnumerable<Replacement> prepared = Embed(changes, encoder);
            index.Commit(generation, progress == null ? prepared : Track(prepared, docs.Length, progress), true,
                stage ? store.StagedCount() : store.ChunkCount());
            if (profile != null && Encoder(profile)?.Profile != profile)
            {
                throw new InvalidOperationException("The embedding profile changed during indexing.");
            }

            store.Publish(generation, activate);
        }
        finally
        {
            index.RetireExcept(store.State().Generation);
        }
    }

    private static IEnumerable<Replacement> Track(IEnumerable<Replacement> stream, int total, Action<int, int> report)
    {
        int completed = 0;
        report(0, total);
        foreach (Replacement item in stream)
        {
            yield return item;
            report(++completed, total);
        }
    }

    private static IEnumerable<Replacement> Embed(IEnumerable<Replacement> changes, IEncoder? encoder)
    {
        if (encoder == null)
        {
            return changes;
        }

        return Batches(changes, encoder);
    }

    private static IEnumerable<Replacement> Batches(IEnumerable<Replacement> changes, IEncoder encoder)
    {
        const int BatchSize = 8;
        // Accumulate short files as well as chunks from a single long document.
        foreach (Replacement[] group in changes.Chunk(BatchSize))
        {
            IEnumerable<(Replacement Owner, int Index, Passage Passage)> records = group.SelectMany(x => x.Records.Select((r, i) => (Owner: x, Index: i, r.Chunk.Passage)));
            foreach ((Replacement Owner, int Index, Passage Passage)[] batch in records.Chunk(BatchSize))
            {
                float[][] vectors = encoder.Passages([.. batch.Select(x => x.Passage)]);
                if (vectors.Length != batch.Length || vectors.Any(v => v.Length != encoder.Dimensions || v.Any(x => !float.IsFinite(x))))
                {
                    throw new InvalidDataException("Incomplete or invalid embedding batch.");
                }

                for (int i = 0; i < batch.Length; i++)
                {
                    (Replacement? owner, int ordinal, Passage _) = batch[i];
                    owner.Records[ordinal] = owner.Records[ordinal] with { Vector = vectors[i] };
                }
            }
            foreach (Replacement? change in group)
            {
                yield return change;
            }
        }
    }
}
