using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;
using Recall.Extraction;
using Recall.Search;
using Recall.Sqlite;

namespace Recall.Tests;

[TestClass]
public class RecoveryTests
{
    [TestMethod]
    public void InterruptedReplaceAndDelete()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            var home = new Workspace(temp.FullName);
            var index = new Corpus(home);
            string file = Path.Combine(home.Home, "guide.md");
            string id;
            using (var db = new Store(home, true))
            {
                Collection collection = db.CreateCollection("work");
                id = collection.Id;
                var ingestion = new Ingestion(db, new Extractor());
                File.WriteAllText(file, "# Timeout\nOldval");
                ingestion.Add(collection, file);
                new Indexing(db, index).Drain();
                Assert.HasCount(1, new Retrieval(db, index).Search([id], "Oldval").Results);
                File.WriteAllText(file, "# Timeout\nNewval");
                ingestion.Update(db.Require("work"), file);
                // Stop after the SQLite transaction, before touching the index.
            }
            using (var db = new Store(home, true))
            {
                SearchResult old = new Retrieval(db, index).Search([id], "Oldval");
                Assert.IsTrue(old.Incomplete);
                Assert.IsEmpty(old.Results);
                string document = db.Pending().Single().DocumentId;
                index.Commit(db.State().Generation, [new(document, [])], false, 0);
                // Stop after the delete commit.
            }
            using (var db = new Store(home, true))
            {
                string document = db.Pending().Single().DocumentId;
                index.Commit(db.State().Generation, [new(document, db.Records(document))], false, 1);
                // Stop after replacement commit, before acknowledgement.
            }
            using (var db = new Store(home, true))
            {
                var indexing = new Indexing(db, index);
                var retrieval = new Retrieval(db, index);
                indexing.Drain();
                Citation hit = retrieval.Search([id], "Newval").Results.Single();
                Assert.AreEqual(2, hit.Revision);
                Assert.AreEqual("Timeout", hit.Heading);
                File.Delete(file);
                indexing.Rebuild();
                Assert.AreEqual(hit, retrieval.Search([id], "Newval").Results.Single());
                db.Remove(db.Require("work"));
                Assert.IsEmpty(retrieval.Search([id], "Newval").Results);
                index.Commit(db.State().Generation, [new(hit.DocumentId, [])], false, 0);
            }
            using (var db = new Store(home, true))
            {
                new Indexing(db, index).Drain();
                Assert.AreEqual(0, db.State().Pending);
                Assert.IsEmpty(index.Keyword(db.State().Generation, [id], "Newval", 10));
            }
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void ScopeBeforeRanking()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            var home = new Workspace(temp.FullName);
            var index = new Corpus(home);
            using var db = new Store(home, true);
            Collection a = db.CreateCollection("a");
            Collection b = db.CreateCollection("b");
            DirectoryInfo dir = temp.CreateSubdirectory("outside");
            for (int i = 0; i < 101; i++)
            {
                File.WriteAllText(Path.Combine(dir.FullName, $"{i}.txt"), "zircon");
            }

            var ingestion = new Ingestion(db, new Extractor());
            ingestion.Add(a, dir.FullName);
            string file = Path.Combine(home.Home, "engine.txt");
            File.WriteAllText(file, "zircon is a mineral");
            ingestion.Add(b, file);
            new Indexing(db, index).Drain();
            var service = new Retrieval(db, index);
            Assert.HasCount(1, index.Keyword(db.State().Generation, [b.Id], "zircon", 1));
            Assert.AreEqual("engine.txt", service.Search([b.Id], "zircon", limit: 1).Results.Single().Path);
            Assert.HasCount(102, service.Search([a.Id, b.Id], "zircon", limit: 120).Results);
            Assert.HasCount(1, service.Search([b.Id], "engine").Results);
            Assert.IsEmpty(service.Search([a.Id], "mineral").Results);
        }
        finally
        {
            temp.Delete(true);
        }
    }
}
