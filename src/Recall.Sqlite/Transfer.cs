using Recall.Core;

namespace Recall.Sqlite;

public sealed partial class Store
{
    // Always copy live rows into our own schema. A scoped export must never carry
    // other collections, deleted pages, the WAL, or the workspace's pending queue.
    public void CopySnapshot(Store origin, string? collectionId = null)
    {
        if (Collections().Length != 0 || State().Pending != 0)
        {
            throw new InvalidOperationException("Use an empty workspace to restore a snapshot.");
        }

        Execute("ATTACH DATABASE $path AS origin", ("$path", origin.Home.Database));
        try
        {
            Transaction(() => Execute("""
                INSERT INTO main.collections SELECT * FROM origin.collections WHERE $id IS NULL OR id=$id;
                INSERT INTO main.sources SELECT * FROM origin.sources WHERE $id IS NULL OR collection=$id;
                INSERT INTO main.documents SELECT * FROM origin.documents WHERE $id IS NULL OR collection=$id;
                INSERT INTO main.chunks SELECT k.* FROM origin.chunks k JOIN main.documents d ON d.id=k.document;
                UPDATE main.state SET (generation,model,fingerprint)=(SELECT generation,model,fingerprint FROM origin.state),
                    sequence=0,warning=NULL;
                """, ("$id", collectionId)));
        }
        finally
        {
            Execute("DETACH DATABASE origin");
        }
    }

    public void ValidateSnapshot()
    {
        Execute("PRAGMA trusted_schema=OFF");
        string[] expected = Schema.ReplaceLineEndings("\n").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        List<string> actual = Query("SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL AND name NOT GLOB 'sqlite_*' ORDER BY rowid",
            r => r.GetString(0).ReplaceLineEndings("\n"));
        if (!actual.SequenceEqual(expected) || One("PRAGMA integrity_check(1)", r => r.GetString(0)) != "ok" ||
            One("SELECT EXISTS(SELECT 1 FROM pragma_foreign_key_check)", r => r.GetBoolean(0)))
        {
            throw new InvalidDataException("Invalid Recall snapshot schema or database contents.");
        }

        IndexState state = State();
        if (state.Pending != 0 || !Id.Valid("generation", state.Generation) ||
            One("""
                SELECT EXISTS(SELECT 1 FROM sources s WHERE folder NOT IN (0,1)
                    OR (folder=0 AND (SELECT count(*) FROM documents d WHERE d.collection=s.collection AND d.source=s.id)<>1))
                    OR EXISTS(SELECT 1 FROM documents WHERE NOT json_valid(locations) OR json_type(locations)<>'array')
                    OR EXISTS(SELECT 1 FROM chunks k JOIN documents d ON k.document=d.id WHERE k.revision<>d.revision)
                    OR EXISTS(SELECT 1 FROM state WHERE (model IS NULL)<>(fingerprint IS NULL))
                """, r => r.GetBoolean(0)))
        {
            throw new InvalidDataException("Inconsistent Recall snapshot.");
        }

        foreach (Collection collection in Collections())
        {
            Core.Collections.ValidateName(collection.Name);
            if (!Id.Valid("col", collection.Id))
            {
                throw new InvalidDataException("Invalid collection ID.");
            }
            foreach (Source source in collection.Sources)
            {
                Source.ValidateName(source.Name);
                if (!Id.Valid("src", source.Id) || source.ScanStatus is not (null or "complete" or "incomplete"))
                {
                    throw new InvalidDataException("Invalid source metadata.");
                }
            }
            foreach (Document doc in Documents([collection.Id]))
            {
                Source.ValidatePath(doc.Path);
                if (!Id.Valid("doc", doc.DocumentId) || doc.Revision < 1 || doc.Hash.Length != 64 ||
                    !doc.Hash.All(char.IsAsciiHexDigitLower) || doc.Title != Path.GetFileNameWithoutExtension(doc.Path))
                {
                    throw new InvalidDataException("Invalid document metadata.");
                }
            }
        }
    }

    public void ImportCollection(Store origin, string name, ITokenCounter? tokens)
    {
        Collection source = origin.Collections().Single();
        Transaction(() =>
        {
            // A new collection identity keeps existing MCP scopes closed. A
            // second import under another name must never upsert the first copy.
            Collection target = this.CreateCollection(name);
            var sources = new Dictionary<string, Source>();
            foreach (Source item in source.Sources)
            {
                Source copy = One("SELECT EXISTS(SELECT 1 FROM sources WHERE id=$id)", r => r.GetBoolean(0), ("$id", item.Id))
                    ? item with { Id = Id.New("src") } : item;
                Register(target.Id, copy);
                if (copy.ScanStatus != null)
                {
                    ScanStatus(copy, copy.ScanStatus);
                }
                sources.Add(item.Id, copy);
            }

            foreach (Document item in origin.Documents([source.Id]))
            {
                Source copy = sources[item.SourceId];
                Extracted content = origin.Load(item.DocumentId).Content;
                bool collision = One("SELECT EXISTS(SELECT 1 FROM documents WHERE id=$id)", r => r.GetBoolean(0), ("$id", item.DocumentId));
                Document document = item with
                {
                    CollectionId = target.Id,
                    Collection = name,
                    SourceId = copy.Id,
                    DocumentId = collision ? Id.New("doc") : item.DocumentId,
                    Processing = Ingestion.Processing(item.Processing.Split(':')[0], tokens)
                };
                SaveDocument(copy, new Stored(document, content), Chunk.Create(document, content, tokens));
            }
        });
    }
}
