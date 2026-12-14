using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;
using Recall.Extraction;
using Recall.Search;
using Recall.Sqlite;

namespace Recall.Tests;

[TestClass]
public class GenerationTests
{
    private sealed class Stub(Profile profile) : IEncoder, IModels
    {
        public Profile Profile => profile;
        public int Dimensions => 1024;
        public float MinimumSimilarity => 0.8f;
        public int Count(string text) => text.Length;
        public bool Interrupt { get; set; }
        public IEncoder Resolve(Profile selected) => selected == Profile ? this : throw new InvalidOperationException();
        public float[] Query(string text) => [1f, .. new float[Dimensions - 1]];

        public float[][] Passages(Passage[] passages)
            => Interrupt ? throw new OperationCanceledException() : [.. passages.Select(x => Query(x.Text))];
    }

    [TestMethod]
    public void FailedSwitchPreservesSelectionAndReaders()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            var home = new Workspace(temp.FullName);
            using var db = new Store(home, true);
            var index = new Corpus(home);
            Collection a = db.CreateCollection("a");
            Collection b = db.CreateCollection("b");
            string file = Path.Combine(home.Home, "test.txt");
            File.WriteAllText(file, "heron " + new string('x', 750));
            var ingest = new Ingestion(db, new Extractor());
            ingest.Add(a, file);
            ingest.Add(b, file);
            File.Delete(file);
            var stub = new Stub(new Profile("test@1", "test"));
            var reports = new List<OperationProgress>();
            var service = new Indexing(db, index, stub, reports.Add);
            service.Drain();
            IndexState original = db.State();
            using var reader = new Store(home, false);
            using (index.Pin(original.Generation))
            {
                Assert.AreEqual(2, db.ChunkCount());
                stub.Interrupt = true;
                Assert.Throws<OperationCanceledException>(() => service.Rebuild(stub.Profile));
                Assert.AreEqual(original, reader.State());
                stub.Interrupt = false;
                using var fault = new SqliteConnection($"Data Source={home.Database};Pooling=false");
                fault.Open();
                using SqliteCommand command = fault.CreateCommand();
                command.CommandText = "CREATE TRIGGER full BEFORE UPDATE OF model ON state BEGIN SELECT RAISE(ABORT,'disk full'); END";
                command.ExecuteNonQuery();
                Assert.Throws<SqliteException>(() => service.Rebuild(stub.Profile));
                Assert.AreEqual(original, reader.State());
                Assert.AreEqual(2, db.ChunkCount());
                Assert.HasCount(2, new Retrieval(reader, index).Search([a.Id, b.Id], "heron").Results);
                command.CommandText = "DROP TRIGGER full";
                command.ExecuteNonQuery();
                reports.Clear();
                service.Rebuild(stub.Profile);
                Assert.AreEqual("Validating model activation", reports[0].Phase);
                Assert.Contains(new OperationProgress("Rechunking all collections", 2, 2, ProgressUnit.Documents), reports);
                Assert.AreEqual(new OperationProgress("Embedding all collections", db.ChunkCount(), db.ChunkCount(), ProgressUnit.Chunks), reports[^3]);
                Assert.AreEqual(new OperationProgress("Finalizing index"), reports[^2]);
                Assert.AreEqual(new OperationProgress("Publishing shared index"), reports[^1]);
                Assert.IsTrue(index.Exists(original.Generation));
                Assert.AreEqual(stub.Profile, reader.State().Profile);
                Assert.AreNotEqual(original.Generation, reader.State().Generation);
                Assert.IsTrue(db.ChunkCount() > 2);
                Assert.AreEqual(1, reader.Documents([a.Id]).Single().Revision);
            }
            index.RetireExcept(db.State().Generation);
            Assert.IsFalse(index.Exists(original.Generation));
        }
        finally
        {
            temp.Delete(true);
        }
    }
}
