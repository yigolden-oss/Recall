using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;
using Recall.Extraction;
using Recall.Search;
using Recall.Sqlite;

namespace Recall.Tests;

[TestClass]
public class RankingTests
{
    [TestMethod]
    public void IncrementalVectorCoverageSurvivesBatchesAndMerges()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            var home = new Workspace(temp.FullName);
            var index = new Corpus(home);
            var encoder = new Encoder();
            using var db = new Store(home, true, () => (encoder.Profile, null));
            Collection a = db.CreateCollection("a");
            var ingestion = new Ingestion(db, new Extractor(), encoder);
            DirectoryInfo folder = temp.CreateSubdirectory("manuals");
            string file = Path.Combine(folder.FullName, "first.txt");
            File.WriteAllText(file, "eligible");
            ingestion.Add(a, folder.FullName);
            var service = new Indexing(db, index, encoder);
            service.Drain();
            for (int i = 0; i < 260; i++)
            {
                File.WriteAllText(Path.Combine(folder.FullName, $"doc{i}.txt"), "outside");
            }

            a = db.Require("a");
            Assert.AreEqual(260, ingestion.Sync(a, folder.FullName, false, false).Added);
            service.Drain();
            var retrieval = new Retrieval(db, index, encoder);
            for (int i = 0; i < 18; i++)
            {
                bool visible = i % 2 != 0;
                File.WriteAllText(file, visible ? "eligible" : "unrelated");
                ingestion.Update(a, file);
                service.Drain();
                SearchResult result = retrieval.Search([a.Id], "query", "semantic", 500);
                Assert.HasCount(visible ? 261 : 260, result.Results);
                if (visible)
                {
                    Assert.AreEqual("eligible", result.Results[^1].Content);
                }
            }
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private sealed class Encoder : IModels, IEncoder
    {
        public int Calls { get; set; }
        public Profile Profile { get; } = new("test@1", "test");
        public int Count(string text) => text.Length;
        public int Dimensions => 384;
        public float MinimumSimilarity => 0.79f;
        public IEncoder Resolve(Profile profile) => this;
        public float[] Query(string text)
        {
            Calls++;
            return [1f, .. new float[383]];
        }

        public float[][] Passages(Passage[] passages) => [.. passages.Select(x =>
        {
            float[] v = new float[384];
            v[0] = x.Text == "outside" ? 1f : x.Text == "eligible" ? 0.8f : 0f;
            v[1] = MathF.Sqrt(1 - v[0] * v[0]);
            return v;
        })];
    }

    [TestMethod]
    public void RankFusionUsesOneBasedRanksAndStableTies()
    {
        CollectionAssert.AreEqual(new[] { "z", "a", "b" }, Retrieval.Fuse(["b", "z"], ["a", "z"]).ToArray());
        CollectionAssert.AreEqual(new[] { "a", "b" }, Retrieval.Fuse(["b", "a"], ["a", "b"]).ToArray());
    }

    [TestMethod]
    public void SemanticAndHybridArePrefiltered()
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
            for (int i = 0; i < 105; i++)
            {
                File.WriteAllText(Path.Combine(dir.FullName, $"{i}.txt"), "outside");
            }

            DirectoryInfo inside = temp.CreateSubdirectory("inside");
            File.WriteAllText(Path.Combine(inside.FullName, "a.txt"), "eligible");
            File.WriteAllText(Path.Combine(inside.FullName, "b.txt"), "unrelated");
            var ingestion = new Ingestion(db, new Extractor());
            ingestion.Add(a, dir.FullName);
            ingestion.Add(b, inside.FullName);
            var encoder = new Encoder();
            var indexing = new Indexing(db, index, encoder);
            var service = new Retrieval(db, index, encoder);
            indexing.Rebuild(encoder.Profile);
            encoder.Calls = 0;
            SearchResult eligible = service.Search([b.Id], "anything", "semantic", 1);
            Assert.AreEqual("eligible", eligible.Results.Single().Content);
            Assert.AreEqual(1, encoder.Calls);
            SearchResult hybrid = service.Search([b.Id], "anything");
            Assert.AreEqual("hybrid", hybrid.Mode);
            Assert.AreEqual(2, encoder.Calls);
            Assert.AreEqual(eligible.Results.Single(), hybrid.Results.Single());
            SearchResult all = service.Search([a.Id, b.Id], "anything", "semantic", 150);
            Assert.HasCount(106, all.Results);
            Assert.AreEqual("eligible", all.Results[^1].Content);
            string[] ids = [.. all.Results[..105].Select(x => x.ChunkId)];
            CollectionAssert.AreEqual(ids.Order(StringComparer.Ordinal).ToArray(), ids);
            Assert.AreEqual(ids[0], service.Search([a.Id], "anything", limit: 1).Results.Single().ChunkId);
            var missing = new Retrieval(db, index);
            Assert.AreEqual("keyword", missing.Search([a.Id], "outside").Mode);
            Assert.Throws<InvalidOperationException>(() => missing.Search([a.Id], "outside", "hybrid"));
            db.RemoveDocument(b.Id, eligible.Results.Single().DocumentId);
            Assert.IsTrue(service.Search([b.Id], "eligible").Incomplete);
            indexing.Drain();
            Assert.IsEmpty(service.Search([b.Id], "anything", "semantic").Results);
        }
        finally
        {
            temp.Delete(true);
        }
    }
}
