using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;
using Recall.Extraction;
using Recall.Sqlite;

namespace Recall.Tests;

[TestClass]
public class StorageTests
{
    [TestMethod]
    public void ImportAndRollback()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            var home = new Workspace(temp.FullName);
            using var store = new Store(home, true);
            Collection a = store.CreateCollection("a");
            Collection b = store.CreateCollection("b");
            DirectoryInfo files = temp.CreateSubdirectory("docs");
            string one = Path.Combine(files.CreateSubdirectory("sub").FullName, "one.md");
            string two = Path.Combine(files.FullName, "two.txt");
            File.WriteAllText(one, "# Test\nHello");
            File.WriteAllText(two, "World");
            var ingest = new Ingestion(store, new Extractor());
            Assert.AreEqual(2, ingest.Add(a, files.FullName).Added);
            a = store.Require("a");
            Assert.AreEqual(2, ingest.Add(a, files.FullName).Unchanged);
            Assert.AreEqual(2, store.State().Pending);
            Document[] docs = store.Documents([a.Id]);
            Assert.AreEqual("sub/one.md", docs[0].Path);
            File.WriteAllText(one, "new");
            Assert.AreEqual(1, ingest.Update(a, one).Updated);
            Document changed = store.Documents([a.Id])[0];
            Assert.AreEqual(docs[0].DocumentId, changed.DocumentId);
            Assert.AreEqual(2, changed.Revision);
            Assert.Throws<ArgumentException>(() => store.RemoveDocument(b.Id, changed.DocumentId));
            store.RemoveDocument(a.Id, docs[1].DocumentId);
            File.WriteAllBytes(one, [0xff]);
            Assert.AreEqual(1, ingest.Update(a, one).Failed);
            File.WriteAllBytes(one, [0xef, 0xbb, 0xbf, 0xff]);
            Assert.AreEqual(1, ingest.Update(a, one).Failed);
            Assert.AreEqual(changed, store.Documents([a.Id]).Single());
            using var db = new SqliteConnection($"Data Source={home.Database};Pooling=false");
            db.Open();
            using SqliteCommand command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER fail BEFORE INSERT ON pending BEGIN SELECT RAISE(ABORT,'forced failure'); END";
            command.ExecuteNonQuery();
            File.WriteAllText(one, "uncommitted");
            Assert.AreEqual(1, ingest.Update(a, one).Failed);
            Assert.AreEqual(4, store.State().Pending);
            Assert.AreEqual(changed, store.Documents([a.Id]).Single());
            command.CommandText = "SELECT text FROM chunks";
            Assert.AreEqual("new", command.ExecuteScalar());
            Assert.IsTrue(File.Exists(two));
        }
        finally
        {
            temp.Delete(true);
        }
    }
}
