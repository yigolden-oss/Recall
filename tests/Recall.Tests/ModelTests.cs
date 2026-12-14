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
        var root = Environment.GetEnvironmentVariable("RECALL_TEST_MODELS");
        if (root == null)
            Assert.Inconclusive("Set RECALL_TEST_MODELS to the directory containing both catalog revisions.");
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var home = new Workspace(temp.FullName);
            using var models = new Models(home, root);
            const string key = "multilingual-e5-small@int8-v1";
            var bundled = models.Find(key);
            Assert.Throws<ArgumentException>(() => models.Remove(key, null));
            var installed = models.Install(bundled.Directory);
            Assert.AreEqual("user", installed.Source);
            Assert.Throws<InvalidOperationException>(() => models.Remove(key, installed.Profile));
            Assert.Throws<IOException>(() => models.Stage(stage =>
            {
                File.WriteAllText(Path.Combine(stage, "partial"), "partial");
                throw new IOException("interrupted");
            }));
            var other = temp.CreateSubdirectory("test");
            var manifestFile = Path.Combine(other.FullName, "manifest.json");
            string json = File.ReadAllText(Path.Combine(bundled.Directory, "manifest.json"));
            File.WriteAllText(manifestFile, json.Replace("model.onnx", "../model.onnx"));
            Assert.Throws<InvalidDataException>(() => models.Install(other.FullName));
            File.WriteAllText(manifestFile, json);
            foreach (var file in new[] { "model.onnx", "tokenizer.json", "LICENSE" })
                File.WriteAllText(Path.Combine(other.FullName, file), "bad");
            Assert.Throws<InvalidDataException>(() => models.Install(other.FullName));
            Assert.IsEmpty(Directory.GetFileSystemEntries(home.Staging));
            Assert.AreEqual(installed.Profile, models.Discover(key).Single(x => x.Source == "user").Profile);
            models.Remove(key, null);
            Assert.AreEqual("bundled", models.Discover(key).Single().Source);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void InvalidPackageIsVisible()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            using var models = new Models(new Workspace(temp.FullName), temp.FullName);
            Assert.IsEmpty(models.Discover());
            var dir = temp.CreateSubdirectory("test/v1");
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
        var root = Environment.GetEnvironmentVariable("RECALL_TEST_MODELS");
        if (root == null)
            Assert.Inconclusive("Set RECALL_TEST_MODELS to the directory containing both catalog revisions.");
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var home = new Workspace(temp.FullName);
            using var models = new Models(home, root);
            string key = "multilingual-e5-small@int8-v1";
            var bundled = models.Find(key);
            var path = Directory.CreateDirectory(Path.Combine(home.Models, "multilingual-e5-small", "int8-v1")).FullName;
            foreach (var file in Directory.GetFiles(bundled.Directory))
                File.Copy(file, Path.Combine(path, Path.GetFileName(file)));
            Assert.AreEqual(2, models.Discover(key).Count(p => p.Error == null));
            var other = models.Find("multilingual-e5-small@fp32-v1");
            File.Copy(Path.Combine(other.Directory, "model.onnx"), Path.Combine(path, "model.onnx"), true);
            File.WriteAllText(Path.Combine(path, "manifest.json"),
                File.ReadAllText(Path.Combine(other.Directory, "manifest.json")).Replace("fp32-v1", "int8-v1"));
            StringAssert.Contains(Assert.Throws<InvalidOperationException>(() => models.Find(key)).Message, "Conflicting");
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void ReferenceInference()
    {
        var root = Environment.GetEnvironmentVariable("RECALL_TEST_MODELS");
        if (root == null)
            Assert.Inconclusive("Set RECALL_TEST_MODELS to the directory containing both catalog revisions.");
        using var models = new Models(new Workspace(root), root);
        foreach (string revision in new[] { "int8-v1", "fp32-v1" })
        {
            var package = models.Find($"multilingual-e5-small@{revision}");
            var encoder = (E5)models.Resolve(package.Profile);
            Assert.AreSame(encoder, models.Resolve(package.Profile));
            CollectionAssert.AreEqual(new long[] { 0, 41, 1294, 12, 33600, 31, 2 }, encoder.Encode("query: hello"));
            CollectionAssert.AreEqual(new long[] { 0, 46692, 12, 6, 23883, 610, 2767, 6, 82500, 26216, 2 }, encoder.Encode("passage: 雲と海 天氣 café"));
            var vector = encoder.Query("hello");
            Assert.HasCount(384, vector);
            Assert.AreEqual(1f, vector.Sum(x => x * x), 0.00001f);
            float[] reference = revision == "int8-v1" ? [0.02804998f, 0.00252788f, -0.02600994f] : [0.01802533f, 0.00828546f, -0.03199621f];
            for (int i = 0; i < reference.Length; i++)
                Assert.AreEqual(reference[i], vector[i], 0.0001f);
            var text = string.Concat(Enumerable.Repeat("雲と海 天氣 café ", 200));
            var content = new Extracted(text, [new Section(0, text.Length, new string('雲', 800), null, [])]);
            var chunks = Chunker.Split(content, encoder).ToArray();
            Assert.IsTrue(chunks.Length > 1);
            Assert.HasCount(chunks.Length, encoder.Passages(chunks));
            Assert.Throws<ArgumentException>(() => encoder.Query(text));
        }
    }
}
