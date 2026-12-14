using System.Text.Json;

using Microsoft.Data.Sqlite;

using Recall.Core;

namespace Recall.Sqlite;

public sealed partial class Store
{
    public Operation[] Pending() => [.. Query("SELECT sequence,collection,document,revision,deleted FROM pending ORDER BY sequence",
        r => new Operation(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetBoolean(4)))];

    public int ChunkCount() => One("SELECT count(*) FROM chunks", r => r.GetInt32(0));

    private const string SelectRecords = "SELECT " + Columns + ",k.id,k.ordinal,k.start,k.end,k.heading,k.page,k.first_line,k.last_line,k.text"
        + FromDocuments + " JOIN chunks k ON k.document=d.id AND k.revision=d.revision WHERE ";

    private static int? Number(SqliteDataReader r, int column) => r.IsDBNull(column) ? null : r.GetInt32(column);

    private static Record ReadRecord(SqliteDataReader r) => new(ReadDocument(r), new Chunk(r.GetString(10), r.GetInt32(11),
        new Passage(r.GetInt32(12), r.GetInt32(13), Optional(r, 14), Number(r, 15), Number(r, 16), Number(r, 17), r.GetString(18))));

    public Record[] Records(string documentId)
        => [.. Query(SelectRecords + "d.id=$id ORDER BY k.ordinal", ReadRecord, ("$id", documentId))];

    public HashSet<string> CurrentChunks(string[] scope, string[] ids)
        => Query("SELECT k.id" + FromDocuments + """
             JOIN chunks k ON k.document=d.id AND k.revision=d.revision
             WHERE k.id IN (SELECT value FROM json_each($ids)) AND
            """ + Scope, r => r.GetString(0), Allowed(scope),
            ("$ids", JsonSerializer.Serialize(ids, StorageJson.Default.StringArray))).ToHashSet(StringComparer.Ordinal);

    public Citation[] Citations(string[] scope, string[] chunks)
        => [.. Query(SelectRecords + Scope + " AND k.id IN (SELECT value FROM json_each($ids))", r => Citation.From(ReadRecord(r)),
            Allowed(scope), ("$ids", JsonSerializer.Serialize(chunks, StorageJson.Default.StringArray)))];

    public Citation[] Neighbors(string[] scope, string id, int count)
        => [.. Query(SelectRecords + Scope + """
            AND k.document=(SELECT document FROM chunks WHERE id=$id)
            AND k.ordinal BETWEEN (SELECT ordinal-$n FROM chunks WHERE id=$id AND revision=d.revision)
                              AND (SELECT ordinal+$n FROM chunks WHERE id=$id AND revision=d.revision)
            ORDER BY k.ordinal
            """, r => Citation.From(ReadRecord(r)), Allowed(scope), ("$id", id), ("$n", count))];

    public DocumentRange? Range(string[] scope, string id, int offset, int length, int? expectedRevision = null)
        => Query("SELECT " + Columns + ",d.text" + FromDocuments + " WHERE d.id=$id AND " + Scope, r =>
        {
            if (expectedRevision != null && expectedRevision != r.GetInt32(6))
            {
                throw new RevisionChangedException();
            }
            string text = r.GetString(10);
            if (offset > text.Length || (offset < text.Length && char.IsLowSurrogate(text[offset])))
            {
                throw new ArgumentException("Offset must be a character boundary inside the document.");
            }

            int end = offset + Math.Min(text.Length - offset, length);
            if (end < text.Length && char.IsLowSurrogate(text[end]))
            {
                end--;
            }

            if (end == offset && offset < text.Length)
            {
                throw new ArgumentException("Increase length to fit the next character.");
            }

            return new DocumentRange(ReadDocument(r), offset, end - offset, text.Length, text[offset..end]);
        }, ("$id", id), Allowed(scope)).SingleOrDefault();

    public void Acknowledge(long sequence) => Transaction(() =>
    {
        Execute("UPDATE state SET sequence=$sequence", ("$sequence", sequence));
        Execute("DELETE FROM pending WHERE sequence<=$sequence", ("$sequence", sequence));
    });

    public Stored Load(string documentId)
        => One("SELECT " + Columns + ",d.text,d.locations" + FromDocuments + " WHERE d.id=$id", r =>
            new Stored(ReadDocument(r), new Extracted(r.GetString(10),
                JsonSerializer.Deserialize(r.GetString(11), StorageJson.Default.SectionArray)!)), ("$id", documentId));

    // Connection-private tables disappear on rollback, crash or close. The active
    // tables stay readable throughout tokenization and inference.
    public void BeginStage() => Execute("""
        DROP TABLE IF EXISTS temp.staged_chunks;
        DROP TABLE IF EXISTS temp.staged_versions;
        CREATE TEMP TABLE staged_chunks AS SELECT * FROM chunks WHERE 0;
        CREATE INDEX temp.staged_doc ON staged_chunks(document,ordinal);
        CREATE TEMP TABLE staged_versions(id TEXT PRIMARY KEY, processing TEXT NOT NULL);
        """);

    public void Stage(Document document, Chunk[] chunks)
    {
        Execute("INSERT INTO staged_versions VALUES($id,$processing)", ("$id", document.DocumentId), ("$processing", document.Processing));
        ReplaceChunks(document, chunks, staging: true);
    }

    public Record[] StagedRecords(string documentId)
        => [.. Query(SelectRecords.Replace("JOIN chunks", "JOIN staged_chunks") + "d.id=$id ORDER BY k.ordinal",
            ReadRecord, ("$id", documentId))];

    public int StagedCount() => One("SELECT count(*) FROM staged_chunks", r => r.GetInt32(0));

    public void Publish(string generation, Profile? activate = null) => Transaction(() =>
    {
        if (activate != null)
        {
            Execute("""
                DELETE FROM chunks;
                INSERT INTO chunks SELECT * FROM staged_chunks;
                UPDATE documents SET processing=(SELECT processing FROM staged_versions WHERE id=documents.id);
                UPDATE state SET model=$model,fingerprint=$fingerprint,warning=NULL;
                """, ("$model", activate.Key), ("$fingerprint", activate.Fingerprint));
        }
        Execute("UPDATE state SET generation=$generation,sequence=coalesce((SELECT max(sequence) FROM pending),sequence)", ("$generation", generation));
        Execute("DELETE FROM pending");
    });
}
