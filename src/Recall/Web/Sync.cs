using System.Security.Cryptography;
using System.Text.Json;

using Microsoft.AspNetCore.Http;

using Recall.Core;
using Recall.Embeddings;
using Recall.Sqlite;
using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed partial class LibraryApi
{
    private readonly SemaphoreSlim _scan = new(1);

    private static SyncReview Review(Store store, Collection collection, string path, string? name, bool prune)
    {
        using var models = new Models(store.Home);
        var decisions = new List<FileDecision>();
        Source source = collection.Folder(name);
        Changes changes = Program.Ingest(store, models).Sync(collection, path, true, prune, source.Name, decisions);
        PathChange[] paths = [.. decisions.OrderBy(d => d.Path, StringComparer.Ordinal).Select(d =>
            new PathChange(d.Path, d.Action, d.DocumentId, d.Revision, d.Hash, d.Processing, d.Error))];
        var review = new SyncReview("", collection.Id, prune, WriteContext.Summary(changes),
            [new SourceReview(source.Id, source.Name, path, paths)]);
        byte[] digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(review, Json.SyncReview));
        return review with { Digest = Convert.ToHexStringLower(digest) };
    }

    private async Task<IResult> PreviewAsync(HttpRequest request, string collectionId)
    {
        PreviewRequest input = await ApiFailure.ReadAsync(request, Json.PreviewRequest);
        if (!_scan.Wait(0))
        {
            throw new ApiFailure(409, "busy", "Another folder preview is running. Try again when it finishes.");
        }
        try
        {
            using FileStream guard = Workspace.OpenLock(Path.Combine(home.Home, "writer.lock"), false, false, timeout: 0);
            using var store = new Store(home, false, snapshot: true);
            return TypedResults.Json(Review(store, Require(store, collectionId), Absolute(input.Path), input.Source, input.Prune), Json.SyncReview);
        }
        finally
        {
            _scan.Release();
        }
    }

    private async Task<IResult> SyncAsync(HttpContext context, string collectionId)
    {
        SyncRequest input = await ApiFailure.ReadAsync(context.Request, Json.SyncRequest);
        if (string.IsNullOrEmpty(input.Digest))
        {
            throw new ArgumentException("Preview the folder before applying changes.");
        }
        return _writes.Start(context.Response, store =>
        {
            Collection collection = Require(store, collectionId);
            string path = Absolute(input.Path);
            SyncReview current = Review(store, collection, path, input.Source, input.Prune);
            if (current.Digest != input.Digest)
            {
                throw new ApiFailure(409, "plan_changed", "The folder changed since the preview. Refresh the preview and review the paths again.");
            }
            var approved = current.Sources.SelectMany(s => s.Paths).Where(p => p.Action == "removed")
                .Select(p => p.DocumentId!).ToHashSet(StringComparer.Ordinal);
            return new(collection.Name, "Syncing folder", work =>
                work.Imported(work.Ingest.Sync(collection, path, false, input.Prune, input.Source, approvedRemovals: approved)));
        });
    }
}
