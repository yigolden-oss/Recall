using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;
using Recall.Extraction;
using Recall.Sqlite;

namespace Recall.Tests;

[TestClass]
public class TransferTests
{
    [TestMethod]
    public void ScopeAndMergeLiveRowsAcrossOpenWalConnections()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            using var origin = new Store(new Workspace(temp.CreateSubdirectory("origin").FullName), true);
            using var snapshot = new Store(new Workspace(temp.CreateSubdirectory("snapshot").FullName), true);
            using var target = new Store(new Workspace(temp.CreateSubdirectory("target").FullName), true);
            Collection a = origin.CreateCollection("a");
            Collection b = origin.CreateCollection("b");
            string file = Path.Combine(temp.FullName, "note.md");
            var ingest = new Ingestion(origin, new Extractor());
            File.WriteAllText(file, "Private content");
            ingest.Add(b, file);
            File.WriteAllText(file, "Public content");
            ingest.Add(a, file);
            Assert.AreEqual(2, origin.State().Pending);
            snapshot.CopySnapshot(origin, a.Id);
            snapshot.ValidateSnapshot();
            Assert.AreEqual(0, snapshot.State().Pending);
            Assert.AreEqual(1, snapshot.Collections().Length);
            Document doc = origin.Documents([a.Id]).Single();
            Assert.AreEqual(doc, snapshot.Documents([a.Id]).Single());
            Assert.AreEqual(1, snapshot.ChunkCount());
            target.ImportCollection(snapshot, "first", null);
            Assert.Throws<ArgumentException>(() => target.ImportCollection(snapshot, "first", null));
            target.ImportCollection(snapshot, "second", null);
            Assert.AreEqual(2, target.State().Pending);
            Document first = target.Documents([target.Require("first").Id]).Single();
            Document second = target.Documents([target.Require("second").Id]).Single();
            Assert.AreEqual(doc.DocumentId, first.DocumentId);
            Assert.AreNotEqual(first.SourceId, second.SourceId);
            Assert.AreNotEqual(first.DocumentId, second.DocumentId);
            Assert.AreEqual("Public content", target.Load(second.DocumentId).Content.Text);
            Assert.Throws<InvalidOperationException>(() => target.CopySnapshot(snapshot));
        }
        finally
        {
            temp.Delete(true);
        }
    }
}
