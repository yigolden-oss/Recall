namespace Recall.Web.Contracts;

public sealed record ModelView(string Key, string Source, string? Directory, int? Dimensions, string? Fingerprint,
    bool Compatible, string Validation, bool Active, string IndexStatus, string? Adapter, int? TokenLimit);
public sealed record CatalogItem(string Key, long Bytes);
public sealed record ModelCatalog(ModelView[] Packages, CatalogItem[] Catalog);
public sealed record InstallModel(string Path);
public sealed record DownloadModel(string Key);
