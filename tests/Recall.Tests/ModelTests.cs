using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;
using Recall.Embeddings;

namespace Recall.Tests;

[TestClass]
public class ModelTests
{
    [TestMethod]
    public void AtomicInstallationAndRemoval()
    {
        string? root = Environment.GetEnvironmentVariable("RECALL_TEST_MODELS");
        if (root == null)
        {
            Assert.Inconclusive("Set RECALL_TEST_MODELS to the directory containing both E5 revisions.");
        }

        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            var home = new Workspace(temp.FullName);
            using var models = new Models(home, root);
            const string Key = "multilingual-e5-small@int8-v1";
            Package bundled = models.Find(Key);
            Assert.Throws<ArgumentException>(() => models.Remove(Key, null));
            var reports = new List<OperationProgress>();
            Package installed = models.Install(bundled.Directory, reports.Add);
            OperationProgress transferred = reports.Last(x => x.Phase == "Copying model");
            OperationProgress verified = reports.Last(x => x.Phase == "Verifying model package");
            Assert.AreEqual(Download.Catalog[Key].Bytes, verified.Processed);
            Assert.AreEqual(verified.Total, verified.Processed);
            Assert.AreEqual(transferred.Total, transferred.Processed);
            Assert.IsTrue(transferred.Total > 100_000_000);
            CollectionAssert.AreEqual(new[] { "Reading model package", "Copying model", "Verifying model package",
                "Checking model inference", "Installing model" }, reports.Select(x => x.Phase).Distinct().ToArray());
            Assert.AreEqual("user", installed.Source);
            Assert.Throws<InvalidOperationException>(() => models.Remove(Key, installed.Profile));
            Assert.Throws<IOException>(() => models.Stage(stage =>
            {
                File.WriteAllText(Path.Combine(stage, "partial"), "partial");
                throw new IOException("interrupted");
            }));
            DirectoryInfo other = temp.CreateSubdirectory("test");
            string manifestFile = Path.Combine(other.FullName, "manifest.json");
            string json = File.ReadAllText(Path.Combine(bundled.Directory, "manifest.json"));
            File.WriteAllText(manifestFile, json.Replace("model.onnx", "../model.onnx"));
            Assert.Throws<InvalidDataException>(() => models.Install(other.FullName));
            File.WriteAllText(manifestFile, json);
            foreach (string? file in new[] { "model.onnx", "tokenizer.json", "LICENSE" })
            {
                File.WriteAllText(Path.Combine(other.FullName, file), "bad");
            }

            Assert.Throws<InvalidDataException>(() => models.Install(other.FullName));
            Assert.IsEmpty(Directory.GetFileSystemEntries(home.Staging));
            Assert.AreEqual(installed.Profile, models.Discover(Key).Single(x => x.Source == "user").Profile);
            models.Remove(Key, null);
            Assert.AreEqual("bundled", models.Discover(Key).Single().Source);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void InvalidPackageIsVisible()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            using var models = new Models(new Workspace(temp.FullName), temp.FullName);
            Assert.IsEmpty(models.Discover());
            DirectoryInfo dir = temp.CreateSubdirectory("test/v1");
            File.WriteAllText(Path.Combine(dir.FullName, "manifest.json"), "{}");
            Assert.IsNotNull(models.Discover().Single().Error);
            Assert.Throws<ArgumentException>(() => ModelKey.Parse("../bad@v1"));
            Assert.Throws<ArgumentException>(() => ModelKey.Parse("bad@.."));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void DiscoveryConflicts()
    {
        string? root = Environment.GetEnvironmentVariable("RECALL_TEST_MODELS");
        if (root == null)
        {
            Assert.Inconclusive("Set RECALL_TEST_MODELS to the directory containing both E5 revisions.");
        }

        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            var home = new Workspace(temp.FullName);
            using var models = new Models(home, root);
            const string Key = "multilingual-e5-small@int8-v1";
            Package bundled = models.Find(Key);
            string path = Directory.CreateDirectory(Path.Combine(home.Models, "multilingual-e5-small", "int8-v1")).FullName;
            foreach (string file in Directory.GetFiles(bundled.Directory))
            {
                File.Copy(file, Path.Combine(path, Path.GetFileName(file)));
            }

            Assert.AreEqual(2, models.Discover(Key).Count(p => p.Error == null));
            Package other = models.Find("multilingual-e5-small@fp32-v1");
            File.Copy(Path.Combine(other.Directory, "model.onnx"), Path.Combine(path, "model.onnx"), true);
            File.WriteAllText(Path.Combine(path, "manifest.json"),
                File.ReadAllText(Path.Combine(other.Directory, "manifest.json")).Replace("fp32-v1", "int8-v1"));
            StringAssert.Contains(Assert.Throws<InvalidOperationException>(() => models.Find(Key)).Message, "Conflicting");
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void QwenManifestRejectsIncompatibleSettings()
    {
        string source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "qwen3");
        Assert.AreEqual("qwen3-embedding-0.6b@int8-v1", Manifest.Read(source).Key);
        string json = File.ReadAllText(Path.Combine(source, "manifest.json"));
        DirectoryInfo temp = Directory.CreateTempSubdirectory();
        try
        {
            foreach (string changed in new[] { json.Replace("1024", "384"), json.Replace("last_token", "mean"),
                json.Replace("position_ids", "token_type_ids"), json.Replace("Instruct:", "query:") })
            {
                File.WriteAllText(Path.Combine(temp.FullName, "manifest.json"), changed);
                Assert.Throws<InvalidDataException>(() => Manifest.Read(temp.FullName));
            }
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void QwenReferenceInference()
    {
        string? root = Environment.GetEnvironmentVariable("RECALL_TEST_MODELS");
        if (root == null || !Directory.Exists(Path.Combine(root, "qwen3-embedding-0.6b", "int8-v1")))
        {
            Assert.Inconclusive("Install the optional Qwen3 package in RECALL_TEST_MODELS.");
        }

        using var models = new Models(new Workspace(root), root);
        Package package = models.Find("qwen3-embedding-0.6b@int8-v1");
        var encoder = (OnnxEncoder)models.Resolve(package.Profile);
        Assert.AreEqual(151643L, encoder.Encode("hello")[^1]);
        Assert.AreEqual("Heading\nText", Chunker.Input("Heading", "Text", encoder));
        float[] query = encoder.Query("What is the capital of China?");
        Assert.HasCount(1024, query);
        Assert.AreEqual(1f, query.Sum(x => x * x), 0.00001f);

        static Passage Document(string text) => new(0, text.Length, null, null, 1, 1, text);
        Passage answer = Document("The capital of China is Beijing.");
        Passage unrelated = Document("Gravity is a force that attracts two bodies towards each other and gives objects weight.");
        float[][] batch = encoder.Passages([answer, unrelated]);
        static float Dot(float[] a, float[] b) => a.Zip(b, (x, y) => x * y).Sum();
        Assert.IsTrue(Dot(query, batch[0]) > encoder.MinimumSimilarity);
        Assert.IsTrue(Dot(query, batch[1]) < encoder.MinimumSimilarity);
        Assert.IsTrue(Dot(batch[0], encoder.Passages([answer])[0]) > 0.95f);
    }

    [TestMethod]
    public void ReferenceInference()
    {
        string? root = Environment.GetEnvironmentVariable("RECALL_TEST_MODELS");
        if (root == null)
        {
            Assert.Inconclusive("Set RECALL_TEST_MODELS to the directory containing both E5 revisions.");
        }

        using var models = new Models(new Workspace(root), root);
        foreach (string revision in new[] { "int8-v1", "fp32-v1" })
        {
            Package package = models.Find($"multilingual-e5-small@{revision}");
            var encoder = (OnnxEncoder)models.Resolve(package.Profile);
            Assert.AreSame(encoder, models.Resolve(package.Profile));
            CollectionAssert.AreEqual(new long[] { 0, 41, 1294, 12, 33600, 31, 2 }, encoder.Encode("query: hello"));
            CollectionAssert.AreEqual(new long[] { 0, 46692, 12, 6, 23883, 610, 2767, 6, 82500, 26216, 2 }, encoder.Encode("passage: 雲と海 天氣 café"));
            float[] vector = encoder.Query("hello");
            Assert.HasCount(384, vector);
            Assert.AreEqual(1f, vector.Sum(x => x * x), 0.00001f);
            float[] reference = revision == "int8-v1" ? [0.02804998f, 0.00252788f, -0.02600994f] : [0.01802533f, 0.00828546f, -0.03199621f];
            for (int i = 0; i < reference.Length; i++)
            {
                Assert.AreEqual(reference[i], vector[i], 0.0001f);
            }

            string text = string.Concat(Enumerable.Repeat("雲と海 天氣 café ", 200));
            var content = new Extracted(text, [new Section(0, text.Length, new string('雲', 800), null, [])]);
            Passage[] chunks = [.. Chunker.Split(content, encoder)];
            Assert.IsTrue(chunks.Length > 1);
            Assert.HasCount(chunks.Length, encoder.Passages(chunks));
            Assert.Throws<ArgumentException>(() => encoder.Query(text));
        }
    }
}
