using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using Recall.Core;
using Recall.Extraction;
using Recall.Sqlite;
using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed partial class LibraryApi
{
    private readonly Operations _writes = new(home);
    public Task Drain() => _writes.Drain();

    private void MapManagement(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/operations/{id}", _writes.Status).AllowAnonymous();
        app.MapGet("/api/operations/{id}/events", _writes.Events).AllowAnonymous();
        app.MapPost("/api/collections", CreateAsync);
        app.MapDelete(CollectionRoute, Delete);
        app.MapPost(CollectionRoute + "/reindex", Reindex);
        app.MapPost(CollectionRoute + "/sources", ImportAsync);
        app.MapPost(DocumentsRoute + "/{id}/update", UpdateAsync);
        app.MapDelete(DocumentsRoute + "/{id}", Remove);
    }

    private async Task<IResult> CreateAsync(HttpRequest body, HttpResponse response)
    {
        CreateCollection request = await ApiFailure.ReadAsync(body, Json.CreateCollection);
        return _writes.Start(response, store =>
        {
            store.ValidateName(request.Name);
            return new(request.Name, "Creating collection", work => work.Created(work.Store.CreateCollection(request.Name).Id));
        });
    }

    private IResult Delete(HttpContext context, string collectionId)
        => _writes.Start(context.Response, store =>
        {
            Collection collection = Require(store, collectionId);
            return new(collection.Name, "Removing collection", work => work.Store.Remove(collection));
        });

    private IResult Reindex(HttpContext context, string collectionId)
        => _writes.Start(context.Response, store =>
        {
            Require(store, collectionId);
            return new("All collections", "Rebuilding index", work => work.Index.Rebuild());
        });

    private static string Absolute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Contains('\0'))
        {
            throw new ArgumentException("Enter an absolute path on the machine running Recall.");
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private async Task<IResult> ImportAsync(HttpContext context, string collectionId)
    {
        AddSource input = await ApiFailure.ReadAsync(context.Request, Json.AddSource);
        string path = Absolute(input.Path);
        string name = Source.ValidateName(input.Source ?? Path.GetFileName(path));
        return _writes.Start(context.Response, store =>
        {
            Collection collection = Require(store, collectionId);
            bool folder = Directory.Exists(path);
            if (!folder && !File.Exists(path))
            {
                throw ApiFailure.Missing("Source path");
            }
            if (input.Folder != null && input.Folder != folder)
            {
                throw new ArgumentException(folder ? "Select Add folder for a directory." : "Select Add file for a single document.");
            }
            if (!folder && !new Extractor().Supports(path))
            {
                throw new ArgumentException("Choose Markdown, text or a PDF with extractable text.");
            }
            return new(name, folder ? "Importing folder" : "Adding file", work =>
            {
                Changes changes = work.Ingest.Add(collection, path, name);
                Document? added = null;
                if (!folder && changes.Failed == 0)
                {
                    Source source = Require(work.Store, collectionId).Sources.Single(s => s.Name == name);
                    added = work.Store.Documents([collectionId]).Single(d => d.SourceId == source.Id);
                }
                work.Imported(changes, added);
            });
        });
    }

    private static Document Tracked(Store store, HttpContext context, string collectionId, string id)
    {
        Document doc = store.FindDocument(collectionId, id) ?? throw ApiFailure.Missing("Document");
        if (Number(context.Request, "revision", doc.Revision, 1) != doc.Revision)
        {
            throw ApiFailure.Stale();
        }
        return doc;
    }

    private async Task<IResult> UpdateAsync(HttpContext context, string collectionId, string id)
    {
        string path = Absolute((await ApiFailure.ReadAsync(context.Request, Json.UpdateFile)).Path);
        return _writes.Start(context.Response, store =>
        {
            Collection collection = Require(store, collectionId);
            Document doc = Tracked(store, context, collectionId, id);
            return new(doc.Path, "Updating from file", work =>
            {
                Changes changes = work.Ingest.Update(collection, doc, path);
                work.Imported(changes, work.Store.FindDocument(collectionId, id));
            });
        });
    }

    private IResult Remove(HttpContext context, string collectionId, string id)
        => _writes.Start(context.Response, store =>
        {
            Document doc = Tracked(store, context, collectionId, id);
            return new(doc.Path, "Removing document", work => work.Store.RemoveDocument(collectionId, id));
        });
}
