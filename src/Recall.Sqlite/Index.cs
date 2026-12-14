using System.Text.Json;
using Microsoft.Data.Sqlite;
using Recall.Core;

namespace Recall.Sqlite;

public sealed partial class Store
{
    public Operation[] Pending() => Query("SELECT sequence,collection,document,revision,deleted FROM pending ORDER BY sequence",
        r => new Operation(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetBoolean(4))).ToArray();

    public int ChunkCount() => One("SELECT count(*) FROM chunks", r => r.GetInt32(0));

    private const string SelectRecords = "SELECT " + Columns + ",k.id,k.ordinal,k.start,k.end,k.heading,k.page,k.first_line,k.last_line,k.text"
        + FromDocuments + " JOIN chunks k ON k.document=d.id AND k.revision=d.revision WHERE ";

    private static int? Number(SqliteDataReader r, int column) => r.IsDBNull(column) ? null : r.GetInt32(column);

    private static Record ReadRecord(SqliteDataReader r) => new(ReadDocument(r), new Chunk(r.GetString(9), r.GetInt32(10),
        new Passage(r.GetInt32(11), r.GetInt32(12), Optional(r, 13), Number(r, 14), Number(r, 15), Number(r, 16), r.GetString(17))));

    public Record[] Records(string documentId) =>
        Query(SelectRecords + "d.id=$id ORDER BY k.ordinal", ReadRecord, ("$id", documentId)).ToArray();

    public Citation[] Citations(string[] scope, string[] chunks) =>
        Query(SelectRecords + Scope + " AND k.id IN (SELECT value FROM json_each($ids))", r => Citation.From(ReadRecord(r)),
            Allowed(scope), ("$ids", JsonSerializer.Serialize(chunks, StorageJson.Default.StringArray))).ToArray();

    public Citation[] Neighbors(string[] scope, string id, int count) =>
        Query(SelectRecords + Scope + """
            AND EXISTS(SELECT 1 FROM chunks anchor WHERE anchor.id=$id AND anchor.document=k.document
              AND anchor.revision=k.revision AND k.ordinal BETWEEN anchor.ordinal-$n AND anchor.ordinal+$n)
            ORDER BY k.ordinal
            """, r => Citation.From(ReadRecord(r)), Allowed(scope), ("$id", id), ("$n", count)).ToArray();

    public DocumentRange? Range(string[] scope, string id, int offset, int length) =>
        Query("SELECT " + Columns + ",d.text" + FromDocuments + " WHERE d.id=$id AND " + Scope, r =>
        {
            var text = r.GetString(9);
            if (offset > text.Length || (offset < text.Length && char.IsLowSurrogate(text[offset])))
                throw new ArgumentException("Offset must be a character boundary inside the document.");
            int end = offset + Math.Min(text.Length - offset, length);
            if (end < text.Length && char.IsLowSurrogate(text[end]))
                end--;
            if (end == offset && offset < text.Length)
                throw new ArgumentException("Increase length to fit the next character.");
            return new DocumentRange(ReadDocument(r), offset, end - offset, text.Length, text[offset..end]);
        }, ("$id", id), Allowed(scope)).SingleOrDefault();

    public void Acknowledge(long sequence) => Transaction(() =>
    {
        Execute("UPDATE state SET sequence=$sequence", ("$sequence", sequence));
        Execute("DELETE FROM pending WHERE sequence<=$sequence", ("$sequence", sequence));
    });

    public void Publish(string generation) => Transaction(() =>
    {
        Execute("UPDATE state SET generation=$generation,sequence=coalesce((SELECT max(sequence) FROM pending),sequence)", ("$generation", generation));
        Execute("DELETE FROM pending");
    });
}
