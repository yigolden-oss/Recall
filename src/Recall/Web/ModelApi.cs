using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using Recall.Core;
using Recall.Embeddings;
using Recall.Search;
using Recall.Sqlite;
using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed partial class LibraryApi
{
    private void MapModels(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/models", Catalog).AllowAnonymous();
        app.MapGet("/api/models/{key}", ModelDetails).AllowAnonymous();
        app.MapPost("/api/models/install", InstallAsync);
        app.MapPost("/api/models/download", DownloadPackageAsync);
        app.MapPost("/api/models/{key}/use", Activate);
        app.MapDelete("/api/models/{key}", RemoveModel);
    }

    private ModelView[] Packages(Store store, string? key = null)
    {
        IndexState state = store.State();
        bool missing = new Retrieval(store, new Corpus(home)).IndexMissing;
        if (key != null)
        {
            ModelKey.Parse(key);
        }
        lock (readers)
        {
            return [.. readers.List(state, indexMissing: missing).Where(m => key == null || m.Key == key)
                .Select(m => new ModelView(m.Key, m.Source, m.Directory, m.Dimensions, m.Fingerprint, m.Compatible, m.Validation,
                    m.Active, m.IndexStatus, m.Manifest?.Adapter, m.Manifest?.TokenLimit))];
        }
    }

    private IResult Catalog()
    {
        using var store = new Store(home, false);
        CatalogItem[] catalog = [.. Download.Catalog.Select(c => new CatalogItem(c.Key, c.Value.Bytes))];
        return TypedResults.Json(new ModelCatalog(Packages(store), catalog), Json.ModelCatalog);
    }

    private IResult ModelDetails(string key)
    {
        using var store = new Store(home, false);
        ModelView[] packages = Packages(store, key);
        return packages.Length > 0 ? TypedResults.Json(packages, Json.ModelViewArray) : throw ApiFailure.Missing("Model");
    }

    private async Task<IResult> InstallAsync(HttpRequest request, HttpResponse response)
    {
        string path = Absolute((await ApiFailure.ReadAsync(request, Json.InstallModel)).Path);
        if (!Directory.Exists(path))
        {
            throw ApiFailure.Missing("Model directory");
        }
        return _writes.Start(response, _ => new("Local model", "Validating local package", work => work.Models.Install(path, work.Progress)));
    }

    private async Task<IResult> DownloadPackageAsync(HttpRequest request, HttpResponse response)
    {
        string key = (await ApiFailure.ReadAsync(request, Json.DownloadModel)).Key;
        if (string.IsNullOrWhiteSpace(key) || !Download.Catalog.ContainsKey(key))
        {
            throw new ArgumentException("Choose a known catalog revision.");
        }
        return _writes.Start(response, _ => new(key, "Downloading and validating package", work =>
        {
            try
            {
                Download.Install(work.Models, key, work.Progress);
            }
            catch (Exception e) when (e is HttpRequestException or HttpIOException or TaskCanceledException)
            {
                throw new ApiFailure(502, "download_failed",
                    "Model download failed. Check your connection or use Install from folder with a local package.");
            }
        }));
    }

    private IResult Activate(HttpResponse response, string key)
        => _writes.Start(response, store =>
        {
            ModelView[] packages = Packages(store, key);
            if (packages.Length == 0)
            {
                throw ApiFailure.Missing("Model");
            }
            if (!packages.Any(m => m.Compatible))
            {
                throw new ApiFailure(409, "incompatible", "Install a compatible package before activation.");
            }
            return new(key, "Validating model for all collections", work => work.Index.Rebuild(work.Models.Find(key).Profile));
        });

    private IResult RemoveModel(HttpResponse response, string key)
        => _writes.Start(response, store =>
        {
            ModelView[] packages = Packages(store, key);
            if (!packages.Any(m => m.Source == "user"))
            {
                throw ApiFailure.Missing("User package");
            }
            if (packages.Any(m => m.Source == "user" && m.Active))
            {
                throw new ApiFailure(409, "active_model", "Activate a different package before removal.");
            }
            return new(key, "Removing model", work => work.Models.Remove(key, work.Store.State().Profile));
        });
}
