using System.Globalization;

using Recall.Core;

using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Recall.Search;

public sealed class Corpus(Workspace home) : IIndex
{
    public const string Format = "leancorpus-4.1.0-v1";

    public void Verify(string generation, int expected)
    {
        using var directory = new MMapDirectory(Folder(generation));
        using var reader = new IndexSearcher(directory);
        CheckCoverage(reader, expected);
    }

    private static Analyser Analyzer() => new(new CJKBigramTokeniser(), new LowercaseFilter(), new StopWordFilter());

    private string Folder(string generation) => Path.Combine(home.Indexes, generation);
    private string Lease(string generation) => Path.Combine(Folder(generation), "lease");

    public bool Exists(string generation) => File.Exists(Lease(generation)) && Directory.EnumerateFiles(Folder(generation), "segments_*").Any();
    public IDisposable Pin(string generation) => Workspace.OpenLock(Lease(generation), false, false);

    public void RetireExcept(string generation)
    {
        foreach (string path in Directory.EnumerateDirectories(home.Indexes, "generation_*"))
        {
            if (Path.GetFileName(path) == generation)
            {
                continue;
            }

            try
            {
                // A shared lease held by a query prevents retirement. Retry at a later publication.
                using (new FileStream(Path.Combine(path, "lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                }
                Directory.Delete(path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Commit(string generation, IEnumerable<Replacement> changes, bool fresh, int? expected)
    {
        // Prepare the entire bounded incremental batch, including inference, before
        // acquiring a lease. Fresh generations have no readers and can stream.
        if (!fresh)
        {
            changes = [.. changes];
        }

        Directory.CreateDirectory(Folder(generation));
        using FileStream lease = Workspace.OpenLock(Lease(generation), true);
        using var directory = new MMapDirectory(Folder(generation));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DefaultAnalyser = Analyzer(),
            BuildHnswOnFlush = false
        }))
        {
            if (!fresh)
            {
                // LeanCorpus applies a queued term deletion to additions in the same commit.
                // Commit deletes first under the exclusive lease. SQLite still owns the pending
                // operations if the process stops at either boundary.
                foreach (Replacement change in changes)
                {
                    writer.DeleteDocuments(new TermQuery("document", change.DocumentId));
                }

                writer.Commit();
            }
            foreach (Replacement change in changes)
            {
                foreach (Record record in change.Records)
                {
                    writer.AddDocument(ToDocument(record));
                }
            }
            writer.Commit();
            // This writer lives for one command. LeanCorpus publishes completed
            // background merges only at a subsequent commit.
            writer.WaitForMerges();
            writer.Commit();
        }
        if (expected == null)
        {
            return;
        }

        using var reader = new IndexSearcher(directory);
        CheckCoverage(reader, expected.Value);
    }

    private static void CheckCoverage(IndexSearcher reader, int expected)
    {
        if (reader.Count(new MatchAllDocsQuery()) != expected)
        {
            throw new InvalidDataException("Index coverage mismatch. Run recall collection reindex <name>.");
        }
    }

    private static LeanDocument ToDocument(Record record)
    {
        Document d = record.Document;
        Passage p = record.Chunk.Passage;
        var doc = new LeanDocument();
        doc.Add(new StringField("collection", d.CollectionId));
        doc.Add(new StringField("document", d.DocumentId));
        doc.Add(new StoredField("chunk", record.Chunk.Id));
        doc.Add(new StoredField("revision", d.Revision.ToString(CultureInfo.InvariantCulture)));
        doc.Add(new StoredField("location", FormattableString.Invariant($"{d.Path}:{p.Page}:{p.FirstLine}:{p.LastLine}")));
        doc.Add(new TextField("title", d.Title, true));
        if (!string.IsNullOrWhiteSpace(p.Heading))
        {
            doc.Add(new TextField("heading", p.Heading, true));
        }

        doc.Add(new TextField("text", p.Text, true));
        if (record.Vector != null)
        {
            doc.Add(new VectorField("embedding", record.Vector));
        }

        return doc;
    }

    public Candidate[] Keyword(string generation, string[] scope, string query, int take)
    {
        var sink = new Terms();
        Analyzer().Analyse(query, sink);
        if (sink.Values.Count == 0)
        {
            return [];
        }

        var words = new BooleanQuery.Builder();
        foreach (string term in sink.Values)
        {
            foreach (string field in new[] { "text", "heading", "title" })
            {
                words.Add(new TermQuery(field, term), Occur.Should);
            }
        }

        var scoped = new BooleanQuery.Builder();
        scoped.Add(new TermInSetQuery("collection", scope) { Boost = 0 }, Occur.Must);
        scoped.Add(words.Build(), Occur.Must);
        return Search(generation, scoped.Build(), take);
    }

    public Candidate[] Semantic(string generation, string[] scope, float[] vector, int take)
    {
        // HNSW is disabled at write time. LeanCorpus scans the unquantized vectors
        // with this prefilter, and scores them by cosine similarity.
        var query = new VectorQuery("embedding", vector, take, filter: new TermInSetQuery("collection", scope));
        return Search(generation, query, take);
    }

    private Candidate[] Search(string generation, Query query, int take)
    {
        using var directory = new MMapDirectory(Folder(generation));
        using var reader = new IndexSearcher(directory);
        TopDocs hits = reader.Search(query, take);
        if (hits.IsPartial)
        {
            throw new IOException("Partial index response. Retry the search.");
        }

        var fields = new HashSet<string> { "chunk" };
        return [.. hits.ScoreDocs.Select(hit => new Candidate(reader.GetStoredFields(hit.DocId, fields)["chunk"][0], hit.Score))];
    }

    private sealed class Terms : ISpanTokenSink
    {
        public HashSet<string> Values { get; } = [];
        public void Add(ReadOnlySpan<char> text, int start, int end, string type, int position, byte[]? payload) => Values.Add(text.ToString());
        public void Add(ReadOnlySpan<char> text, int start, int end, string type, int position, int length, byte[]? payload) => Values.Add(text.ToString());
    }
}
