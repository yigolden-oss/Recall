using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;

using Recall.Core;
using Recall.Embeddings;
using Recall.Search;
using Recall.Sqlite;
using Recall.Web.Contracts;

namespace Recall.Web;

// Resolve IDs against live storage on every request. Only the MCP stdio session
// takes a snapshot of allowed collections at process startup.
internal sealed partial class LibraryApi(Workspace home, Models readers)
{
    private static readonly ApiJson Json = ApiJson.Default;
    private const string CollectionRoute = "/api/collections/{collectionId}";
    private const string DocumentsRoute = CollectionRoute + "/documents";

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/collections", Overview).AllowAnonymous();
        app.MapGet(CollectionRoute, CollectionDetails).AllowAnonymous();
        app.MapGet(DocumentsRoute, Documents).AllowAnonymous();
        app.MapGet(DocumentsRoute + "/{id}", DocumentText).AllowAnonymous();
        app.MapGet(CollectionRoute + "/chunks/{id}", ChunkDetails).AllowAnonymous();
        app.MapPost(CollectionRoute + "/search", SearchAsync).AllowAnonymous();
        MapManagement(app);
        MapModels(app);
        app.MapPost(CollectionRoute + "/sync/preview", PreviewAsync).AllowAnonymous();
        app.MapPost(CollectionRoute + "/sync", SyncAsync);
    }

    private static Collection Require(Store store, string collectionId)
        => store.Collections().SingleOrDefault(x => x.Id == collectionId) ?? throw ApiFailure.Missing("Collection");

    private static CollectionView View(Collection c) => new(c.Id, c.Name, c.Documents, c.Pending, c.IndexStatus,
        [.. c.Sources.Select(s => new SourceView(s.Id, s.Root, s.Folder, s.ScanStatus))]);

    private static string FullPath(Source source, Document document)
        => source.Folder ? Path.Combine(source.Root, document.Path) : source.Root;

    private static DocumentView View(Document d, Source source)
        => new(d.DocumentId, d.SourceId, d.Path, FullPath(source, d), d.Title, d.Revision, d.Hash, d.Processing);

    private static Hit View(Citation c) => new(c.Collection, c.DocumentId, c.ChunkId, c.Path, c.Revision, c.Heading, c.Page,
        c.FirstLine, c.LastLine, c.Start, c.End, c.Content, c.SourceId);

    private static int Number(HttpRequest request, string name, int fallback, int min = 0, int max = int.MaxValue)
    {
        if (!request.Query.TryGetValue(name, out StringValues value))
        {
            return fallback;
        }
        return int.TryParse(value, out int number) && number >= min && number <= max ? number :
            throw new ArgumentException($"Use a {name} from {min} to {max}.");
    }

    private IResult Overview()
    {
        using var store = new Store(home, false);
        var retrieval = new Retrieval(store, new Corpus(home));
        IndexState state = store.State();
        string status = retrieval.IndexMissing ? "missing" : state.Pending == 0 ? "ready" : "pending";
        string? reason = status != "ready" ? "Indexing is incomplete." : state.Profile == null ?
            state.Warning ?? "No embedding model selected." : null;
        if (reason == null && state.Profile != null)
        {
            lock (readers)
            {
                if (!readers.List(state, state.Profile.Key).Any(m => m.Active && m.Compatible))
                {
                    reason = $"Restore the selected model {state.Profile.Key} or activate another revision.";
                }
            }
        }

        return TypedResults.Json(new WorkspaceView([.. retrieval.Collections().Select(View)], Environment.ProcessPath ?? "recall",
            home.Home, status, state.Profile?.Key, reason == null, reason), Json.WorkspaceView);
    }

    private IResult CollectionDetails(string collectionId)
    {
        using var store = new Store(home, false);
        Collection collection = new Retrieval(store, new Corpus(home)).Collections().SingleOrDefault(x => x.Id == collectionId)
            ?? throw ApiFailure.Missing("Collection");
        return TypedResults.Json(View(collection), Json.CollectionView);
    }

    private IResult Documents(HttpRequest request, string collectionId)
    {
        using var store = new Store(home, false);
        Dictionary<string, Source> sources = Require(store, collectionId).Sources.ToDictionary(s => s.Id);
        int offset = Number(request, "offset", 0);
        int limit = Number(request, "limit", 50, 1, 100);
        (Document[] items, int total) = store.FilteredDocuments(collectionId, request.Query["filter"].ToString(), offset, limit);
        DocumentView[] documents = [.. items.Select(d => View(d, sources.GetValueOrDefault(d.SourceId) ?? throw ApiFailure.Stale()))];
        return TypedResults.Json(new DocumentList(documents, total, offset + items.Length < total ? offset + items.Length : null), Json.DocumentList);
    }

    private IResult DocumentText(HttpRequest request, string collectionId, string id)
    {
        using var store = new Store(home, false);
        Collection collection = Require(store, collectionId);
        int? expected = request.Query.ContainsKey("revision") ? Number(request, "revision", 0, 1) : null;
        DocumentRange range = store.Range([collectionId], id, Number(request, "offset", 0), Number(request, "length", 32768, 1, 32768), expected)
            ?? throw ApiFailure.Missing("Document");
        Source source = collection.Sources.SingleOrDefault(s => s.Id == range.Document.SourceId) ?? throw ApiFailure.Stale();
        return TypedResults.Json(new DocumentSlice(View(range.Document, source), range.Offset, range.Length, range.TotalLength, range.Content),
            Json.DocumentSlice);
    }

    private IResult ChunkDetails(HttpRequest request, string collectionId, string id)
    {
        using var store = new Store(home, false);
        Require(store, collectionId);
        Citation[] items = store.Neighbors([collectionId], id, Number(request, "neighbors", 2, 0, 10));
        int i = Array.FindIndex(items, c => c.ChunkId == id);
        if (i < 0)
        {
            throw ApiFailure.Missing("Passage");
        }
        return TypedResults.Json(new PassageContext(View(items[i]), [.. items[..i].Select(View)], [.. items[(i + 1)..].Select(View)]),
            Json.PassageContext);
    }

    private async Task<IResult> SearchAsync(HttpRequest request, string collectionId)
    {
        SearchRequest input = await ApiFailure.ReadAsync(request, Json.SearchRequest);
        using var store = new Store(home, false);
        Require(store, collectionId);
        var retrieval = new Retrieval(store, new Corpus(home), readers);
        SearchResult result;
        // Queries reuse one local encoder. Model activation owns its own, independent session.
        lock (readers)
        {
            result = retrieval.Search([collectionId], input.Query, input.Mode, input.Limit);
        }
        return TypedResults.Json(new Hits(result.Mode, [.. result.Results.Select(View)], result.Reason, result.Incomplete), Json.Hits);
    }
}
