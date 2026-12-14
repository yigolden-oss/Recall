namespace Recall.Core;

public sealed class Indexing(IStore store, IIndex index, IModels? models = null)
{
    private IEncoder? Encoder(Profile? profile) => profile == null ? null :
        (models ?? throw new InvalidOperationException("Missing local model provider.")).Resolve(profile);

    public void Drain()
    {
        var state = store.State();
        if (state.Pending == 0)
            return;
        if (!index.Exists(state.Generation))
        {
            Rebuild();
            return;
        }
        var pending = store.Pending();
        // Earlier operations for the same ID are superseded by its current SQLite revision.
        var latest = pending.Reverse().DistinctBy(op => op.DocumentId).Reverse().ToArray();
        var encoder = latest.All(op => op.Delete) ? null : Encoder(state.Profile);
        // Bound memory even when importing a second large folder. Keep the queue
        // intact until every batch commits and total coverage has been verified.
        foreach (var batch in latest.Chunk(128))
        {
            var changes = batch.Select(op => new Replacement(op.DocumentId, op.Delete ? [] : store.Records(op.DocumentId)));
            int? expected = batch[^1] == latest[^1] ? store.ChunkCount() : null;
            index.Commit(state.Generation, Embed(changes, encoder), false, expected);
        }
        store.Acknowledge(pending[^1].Sequence);
    }

    public void Rebuild(Profile? activate = null)
    {
        var profile = activate ?? store.State().Profile;
        var encoder = Encoder(profile);
        var docs = store.Documents(store.Collections().Select(c => c.Id).ToArray());
        bool stage = activate != null;
        if (stage)
        {
            // Check the actual graph even on an empty database.
            encoder!.Query("Recall activation check");
            store.BeginStage();
            foreach (var document in docs)
            {
                var stored = store.Load(document.DocumentId);
                var version = Ingestion.Processing(document.Processing.Split(':')[0], encoder);
                store.Stage(document with { Processing = version }, Chunk.Create(document, stored.Content, encoder));
            }
        }
        var changes = docs.Select(d => new Replacement(d.DocumentId, stage
            ? store.StagedRecords(d.DocumentId) : store.Records(d.DocumentId)));
        string generation = Id.New("generation");
        try
        {
            index.Commit(generation, Embed(changes, encoder), true, stage ? store.StagedCount() : store.ChunkCount());
            if (profile != null && Encoder(profile)?.Profile != profile)
                throw new InvalidOperationException("The embedding profile changed during indexing.");
            store.Publish(generation, activate);
        }
        finally
        {
            index.RetireExcept(store.State().Generation);
        }
    }

    private static IEnumerable<Replacement> Embed(IEnumerable<Replacement> changes, IEncoder? encoder)
    {
        if (encoder == null)
            return changes;
        return Batches(changes, encoder);
    }

    private static IEnumerable<Replacement> Batches(IEnumerable<Replacement> changes, IEncoder encoder)
    {
        const int batchSize = 8;
        // Accumulate short files as well as chunks from a single long document.
        foreach (var group in changes.Chunk(batchSize))
        {
            var records = group.SelectMany(x => x.Records.Select((r, i) => (Owner: x, Index: i, r.Chunk.Passage)));
            foreach (var batch in records.Chunk(batchSize))
            {
                var vectors = encoder.Passages(batch.Select(x => x.Passage).ToArray());
                if (vectors.Length != batch.Length || vectors.Any(v => v.Length != 384 || v.Any(x => !float.IsFinite(x))))
                    throw new InvalidDataException("Incomplete or invalid embedding batch.");
                for (int i = 0; i < batch.Length; i++)
                {
                    var (owner, ordinal, _) = batch[i];
                    owner.Records[ordinal] = owner.Records[ordinal] with { Vector = vectors[i] };
                }
            }
            foreach (var change in group)
                yield return change;
        }
    }
}
