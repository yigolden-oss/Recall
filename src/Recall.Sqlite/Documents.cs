using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Data.Sqlite;

using Recall.Core;

namespace Recall.Sqlite;

[JsonSerializable(typeof(Section[]))]
[JsonSerializable(typeof(string[]))]
internal partial class StorageJson : JsonSerializerContext;

public sealed partial class Store
{
    public void Register(string collectionId, Source source) => Execute("""
        INSERT INTO sources(id,collection,name,folder) VALUES($s,$c,$name,$folder) ON CONFLICT(id) DO NOTHING
        """, ("$s", source.Id), ("$c", collectionId), ("$name", source.Name), ("$folder", source.Folder));

    public void ScanStatus(Source source, string status)
        => Execute("UPDATE sources SET status=$status WHERE id=$id AND status IS NOT $status", ("$status", status), ("$id", source.Id));

    private const string Columns = "c.id,c.name,d.id,d.source,d.path,d.title,d.revision,d.hash,d.processing,s.name";
    private const string FromDocuments = " FROM documents d JOIN collections c ON c.id=d.collection JOIN sources s ON s.id=d.source ";
    private const string Scope = " c.id IN (SELECT value FROM json_each($scope)) ";
    private static (string, object?) Allowed(string[] ids) => ("$scope", JsonSerializer.Serialize(ids, StorageJson.Default.StringArray));

    private static Document ReadDocument(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        r.GetString(4), r.GetString(5), r.GetInt32(6), r.GetString(7), r.GetString(8), r.GetString(9));

    public Document[] Documents(string[] scope, int offset = 0, int limit = int.MaxValue)
        => [.. Query("SELECT " + Columns + FromDocuments + " WHERE " + Scope + " ORDER BY c.name,d.path,d.id LIMIT $limit OFFSET $offset",
            ReadDocument, Allowed(scope), ("$limit", limit), ("$offset", offset))];

    public Document? FindDocument(string collectionId, string id)
        => Query("SELECT " + Columns + FromDocuments + " WHERE d.id=$id AND c.id=$collection",
            ReadDocument, ("$id", id), ("$collection", collectionId)).SingleOrDefault();

    public (Document[] Items, int Total) FilteredDocuments(string collectionId, string filter, int offset, int limit)
    {
        const string Filtered = FromDocuments + """
             WHERE d.collection=$id AND instr(lower(s.name || '/' || d.path),lower($filter))>0
            """;
        // A short read transaction keeps the page and count consistent during CLI writes.
        Execute("BEGIN");
        try
        {
            int count = One("SELECT count(*)" + Filtered, r => r.GetInt32(0), ("$id", collectionId), ("$filter", filter));
            List<Document> page = Query("SELECT " + Columns + Filtered + " ORDER BY d.path,s.name,d.id LIMIT $limit OFFSET $offset",
                ReadDocument, ("$id", collectionId), ("$filter", filter), ("$limit", limit), ("$offset", offset));
            return ([.. page], count);
        }
        finally
        {
            Execute("ROLLBACK");
        }
    }

    public void Save(Source source, Stored stored, Chunk[] chunks) => Transaction(() => SaveDocument(source, stored, chunks));

    private void SaveDocument(Source source, Stored stored, Chunk[] chunks)
    {
        Document d = stored.Document;
        Register(d.CollectionId, source);
        Execute("""
            INSERT INTO documents VALUES($id,$c,$s,$path,$title,$hash,$processing,$rev,$text,$locations)
            ON CONFLICT(id) DO UPDATE SET hash=excluded.hash,processing=excluded.processing,revision=excluded.revision,
                text=excluded.text,locations=excluded.locations,path=excluded.path,title=excluded.title
            """, ("$id", d.DocumentId), ("$c", d.CollectionId), ("$s", d.SourceId), ("$path", d.Path), ("$title", d.Title),
            ("$hash", d.Hash), ("$processing", d.Processing), ("$rev", d.Revision), ("$text", stored.Content.Text),
            ("$locations", JsonSerializer.Serialize(stored.Content.Sections, StorageJson.Default.SectionArray)));
        ReplaceChunks(d, chunks);
        Execute("INSERT INTO pending(collection,document,revision,deleted) VALUES($c,$id,$rev,0)",
            ("$c", d.CollectionId), ("$id", d.DocumentId), ("$rev", d.Revision));
    }

    private void ReplaceChunks(Document d, Chunk[] chunks, bool staging = false)
    {
        string table = staging ? "staged_chunks" : "chunks";
        if (!staging)
        {
            Execute("DELETE FROM chunks WHERE document=$id", ("$id", d.DocumentId));
        }

        foreach (Chunk chunk in chunks)
        {
            Passage p = chunk.Passage;
            Execute($"INSERT INTO {table} VALUES($id,$d,$r,$i,$h,$start,$end,$page,$first,$last,$text)",
                ("$id", chunk.Id), ("$d", d.DocumentId), ("$r", d.Revision), ("$i", chunk.Ordinal), ("$h", p.Heading),
                ("$start", p.Start), ("$end", p.End), ("$page", p.Page), ("$first", p.FirstLine), ("$last", p.LastLine), ("$text", p.Text));
        }
    }

    public void RemoveDocument(string collectionId, string id) => Transaction(() =>
    {
        Execute("""
            INSERT INTO pending(collection,document,revision,deleted)
            SELECT collection,id,revision,1 FROM documents WHERE collection=$c AND id=$id
            """, ("$c", collectionId), ("$id", id));
        if (One("SELECT changes()", r => r.GetInt32(0)) == 0)
        {
            throw new ArgumentException("Document not found.");
        }

        Execute("DELETE FROM documents WHERE collection=$c AND id=$id", ("$c", collectionId), ("$id", id));
        Execute("""
            DELETE FROM sources WHERE collection=$c AND folder=0 AND NOT EXISTS(SELECT 1 FROM documents d WHERE d.source=sources.id)
            """, ("$c", collectionId));
    });
}
