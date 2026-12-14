using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;
using Recall.Extraction;
using Recall.Search;
using Recall.Sqlite;
using Recall.Transfer;
using Recall.Web;
using Recall.Web.Contracts;

namespace Recall.Tests;

[TestClass]
public class ProgressTests
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    private readonly List<OperationProgress> _reports = [];

    [TestCleanup]
    public void Cleanup() => _temp.Delete(true);

    [TestMethod]
    public void ScanUpdatePreviewAndPrune()
    {
        using var store = new Store(new Workspace(_temp.FullName), true);
        var ingestion = new Ingestion(store, new Extractor(), progress: _reports.Add);
        DirectoryInfo docs = _temp.CreateSubdirectory("private");
        ingestion.Add(store.CreateCollection("a"), docs.FullName);
        Assert.Contains(new OperationProgress("Scanning and extracting files", 0, 0, ProgressUnit.Files), _reports);
        Collection collection = store.Require("a");
        string first = Path.Combine(docs.FullName, "first.txt");
        string second = Path.Combine(docs.FullName, "second.txt");
        File.WriteAllText(first, new string('a', 100_000));
        File.WriteAllText(second, "second");
        Changes added = ingestion.Sync(collection, docs.FullName, false, false);
        Assert.AreEqual(2, added.Added);
        _reports.Clear();
        File.WriteAllText(first, "revised");
        Assert.AreEqual(1, ingestion.Update(collection, first).Updated);
        Assert.AreEqual(new OperationProgress("Reading and extracting file", 0, 1, ProgressUnit.Files), _reports[^2]);
        Assert.AreEqual(new OperationProgress("Reading and extracting file", 1, 1, ProgressUnit.Files), _reports[^1]);
        _reports.Clear();
        File.WriteAllText(second, "preview");
        File.WriteAllText(Path.Combine(docs.FullName, "new.txt"), "new");
        string invalid = Path.Combine(docs.FullName, "bad.txt");
        File.WriteAllBytes(invalid, [0xff, 0x80]);
        IndexState before = store.State();
        Changes preview = ingestion.Sync(collection, docs.FullName, true, true);
        Assert.AreEqual((1, 1, 1, 1), (preview.Added, preview.Updated, preview.Unchanged, preview.Failed));
        Assert.AreEqual(before, store.State());
        CollectionAssert.AreEqual(new long?[] { 0, 1, 2, 3, 4 },
            _reports.Where(x => x.Unit == ProgressUnit.Files && x.Total == null).Select(x => x.Processed).ToArray());
        Assert.AreEqual(new OperationProgress("Scanning and extracting files", 4, 4, ProgressUnit.Files), _reports[^1]);
        Assert.IsFalse(_reports.Any(x => x.Phase.Contains("private") || x.Phase.Contains(".txt")));
        File.Delete(invalid);
        File.Delete(second);
        Assert.AreEqual(1, ingestion.Sync(collection, docs.FullName, false, true).Removed);
        Assert.AreEqual(new OperationProgress("Pruning missing files", 1, 1, ProgressUnit.Files), _reports[^1]);
        Assert.AreEqual(2, ingestion.Sync(collection, docs.FullName, false, false).Unchanged);
        Assert.AreEqual(new OperationProgress("Reconciling files", 0, 0, ProgressUnit.Files), _reports[^1]);
    }

    [TestMethod]
    public void MissingGenerationAndCommittedBatches()
    {
        var home = new Workspace(_temp.FullName);
        using var store = new Store(home, true);
        var index = new Corpus(home);
        var service = new Indexing(store, index, progress: _reports.Add);
        var ingestion = new Ingestion(store, new Extractor());
        Collection collection = store.CreateCollection("a");
        service.Rebuild();
        Assert.Contains(new OperationProgress("Rebuilding index for all collections", 0, 0, ProgressUnit.Documents), _reports);
        DirectoryInfo docs = _temp.CreateSubdirectory("docs");
        for (int i = 0; i < 129; i++)
        {
            File.WriteAllText(Path.Combine(docs.FullName, $"{i}.txt"), "sparrow");
        }
        ingestion.Add(collection, docs.FullName);
        _reports.Clear();
        service.Drain();
        CollectionAssert.AreEqual(new long?[] { 0, 128, 129 },
            _reports.Where(x => x.Phase == "Updating index" && x.Total == 129).Select(x => x.Processed).ToArray());
        Directory.Delete(home.Indexes, true);
        _reports.Clear();
        service.Drain();
        Assert.AreEqual(new OperationProgress("Rebuilding index for all collections", 129, 129, ProgressUnit.Documents), _reports[^3]);
        Assert.AreEqual(new OperationProgress("Finalizing index"), _reports[^2]);
        Assert.AreEqual(new OperationProgress("Publishing shared index"), _reports[^1]);
        Assert.IsTrue(index.Exists(store.State().Generation));
    }

    private sealed class FailingCommit : IIndex
    {
        public bool Exists(string generation) => true;
        public void RetireExcept(string generation) { }
        public IDisposable Pin(string generation) => throw new NotSupportedException();
        public Candidate[] Keyword(string generation, string[] scope, string query, int take) => throw new NotSupportedException();
        public Candidate[] Semantic(string generation, string[] scope, float[] vector, int take) => throw new NotSupportedException();

        public void Commit(string generation, IEnumerable<Replacement> changes, bool fresh, int? expected)
        {
            _ = changes.ToArray();
            throw new IOException("Commit interrupted after enumeration.");
        }
    }

    [TestMethod]
    public void EnumerationDoesNotImplyCommit()
    {
        using var store = new Store(new Workspace(_temp.FullName), true);
        string file = Path.Combine(_temp.FullName, "single.txt");
        File.WriteAllText(file, "sparrow");
        new Ingestion(store, new Extractor()).Add(store.CreateCollection("a"), file);
        var service = new Indexing(store, new FailingCommit(), progress: _reports.Add);

        Assert.Throws<IOException>(service.Drain);
        Assert.AreEqual(new OperationProgress("Updating index", 0, 1, ProgressUnit.Documents), _reports[^1]);
        Assert.Throws<IOException>(() => service.Rebuild());
        Assert.AreEqual(new OperationProgress("Rebuilding index for all collections", 1, 1, ProgressUnit.Documents), _reports[^2]);
        Assert.AreEqual(new OperationProgress("Finalizing index"), _reports[^1]);
        Assert.AreEqual(1, store.State().Pending);
    }

    [TestMethod]
    public void ArchiveRebuildAndUncompressedByteCounts()
    {
        var home = new Workspace(_temp.CreateSubdirectory("origin").FullName);
        using (var origin = new Store(home, true))
        {
            string file = Path.Combine(_temp.FullName, "sample.txt");
            File.WriteAllText(file, new string('z', 20000));
            new Ingestion(origin, new Extractor()).Add(origin.CreateCollection("a"), file);
        }

        foreach (string kind in new[] { "workspace", "collection" })
        {
            bool scoped = kind == "collection";
            string archive = Path.Combine(_temp.FullName, kind + ".recall");
            _reports.Clear();
            ArchiveService.Export(home, archive, scoped ? "a" : null, false, _reports.Add);
            Assert.AreEqual(!scoped, _reports.Any(x => x.Phase == "Publishing shared index"));
            OperationProgress packed = _reports.Last(x => x.Unit == ProgressUnit.Bytes);
            Assert.AreEqual(packed.Total, packed.Processed);
            Assert.IsTrue(packed.Total > new FileInfo(archive).Length);
            _reports.Clear();
            ArchiveService.Import(new Workspace(_temp.CreateSubdirectory(kind).FullName), archive, kind, null, _reports.Add);
            Assert.AreEqual(packed with { Phase = "Extracting archive" }, _reports.Last(x => x.Unit == ProgressUnit.Bytes));
            Assert.AreEqual(scoped, _reports.Any(x => x.Phase == "Publishing shared index"));
            Assert.IsTrue(_reports.Any(x => x.Phase == "Restoring " + kind));
        }
        using var original = new Store(home, false);
        Assert.AreEqual(1, original.State().Pending);
    }

    [TestMethod]
    public void StreamingByteCountsCrossFilesAndDropAnInvalidEstimate()
    {
        var transfer = new ByteProgress("Downloading model", 90000, _reports.Add);
        using var output = new MemoryStream();
        transfer.Copy(new MemoryStream(new byte[80000]), output);
        transfer.Copy(new MemoryStream(new byte[10000]), output);
        Assert.AreEqual(90000L, output.Length);
        Assert.AreEqual(new OperationProgress("Downloading model", 0, 90000, ProgressUnit.Bytes), _reports[0]);
        Assert.AreEqual(new OperationProgress("Downloading model", 90000, 90000, ProgressUnit.Bytes), _reports[^1]);
        Assert.IsTrue(_reports.Count > 3);
        transfer.Advance(1);
        Assert.IsNull(_reports[^1].Total);
    }

    private sealed class FixtureHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            int bytes = url.EndsWith("tokenizer.json", StringComparison.Ordinal) ? 1000 : 80000;
            return new HttpResponseMessage { Content = new StreamContent(new MemoryStream(new byte[bytes])) };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [TestMethod]
    public void CatalogDownloadCountsBothStreamsAndRejectsCorruption()
    {
        var home = new Workspace(_temp.FullName);
        using var models = new Embeddings.Models(home);
        using var handler = new FixtureHandler();
        using var client = new HttpClient(handler);
        const string Key = "multilingual-e5-small@int8-v1";
        Download.Entry entry = Download.Catalog[Key];
        InvalidDataException error = Assert.Throws<InvalidDataException>(() => Download.Install(models, Key, _reports.Add, client));
        StringAssert.Contains(error.Message, "SHA-256 mismatch");
        CollectionAssert.AreEqual(new[] { entry.BaseUrl + entry.Graph, entry.BaseUrl + "tokenizer.json" }, handler.Requests);
        Assert.AreEqual(new OperationProgress("Downloading model", 0, entry.Bytes, ProgressUnit.Bytes), _reports[0]);
        Assert.AreEqual(81000L, _reports.Last(x => x.Phase == "Downloading model").Processed);
        Assert.AreEqual("Verifying model package", _reports[^1].Phase);
        Assert.IsFalse(_reports.Any(x => x.Phase.Contains(entry.BaseUrl)));
        Assert.IsEmpty(Directory.GetFileSystemEntries(home.Staging));
        Assert.IsEmpty(models.UserPackages());
    }

    [TestMethod]
    public void WebThrottlePreservesTransitionsAndFinalCounts()
    {
        var home = new Workspace(_temp.FullName);
        using var store = new Store(home, true);
        using var models = new Embeddings.Models(home);
        var view = new OperationView("id", "url", "target", "Start", "running", 0);
        var work = new WriteContext(store, models, change => view = change(view));
        work.Progress(new("Copying", 0, 6_000_000_000, ProgressUnit.Bytes));
        work.Progress(new("Copying", 1, 6_000_000_000, ProgressUnit.Bytes));
        Assert.AreEqual(0L, view.Processed);
        work.Progress(new("Copying", 6_000_000_000, 6_000_000_000, ProgressUnit.Bytes));
        Assert.AreEqual(6_000_000_000, view.Processed);
        Assert.AreEqual("bytes", view.Unit);
        work.Progress(new("Finalizing"));
        Assert.IsNull(view.Processed);
        Assert.IsNull(view.Total);
        Assert.IsNull(view.Unit);
        work.Imported(new Changes());
        Assert.IsNotNull(view.Changes);
    }
}
