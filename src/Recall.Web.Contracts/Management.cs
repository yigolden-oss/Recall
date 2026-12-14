namespace Recall.Web.Contracts;

public sealed record CreateCollection(string Name);
public sealed record AddSource(string Path, bool? Folder = null, string? Source = null);
public sealed record UpdateFile(string Path);
public sealed record ChangeSummary(int Added, int Updated, int Missing, int Removed, int Unchanged, int Failed, string[] Diagnostics);
public sealed record OperationView(string Id, string StatusUrl, string Target, string Phase, string Status, long ElapsedMs,
    string? CollectionId = null, string? DocumentId = null, int? Revision = null, string? IndexStatus = null,
    ChangeSummary? Changes = null, ApiError? Error = null, long? Processed = null, long? Total = null, string? Unit = null);

public sealed record PreviewRequest(string Path, string? Source = null, bool Prune = false);
public sealed record SyncRequest(string Digest, string Path, string? Source = null, bool Prune = false);
public sealed record PathChange(string Path, string Action, string? DocumentId, int? Revision, string? Hash, string? Processing, string? Error);
public sealed record SourceReview(string SourceId, string Name, string Root, PathChange[] Paths);
public sealed record SyncReview(string Digest, string CollectionId, bool Prune, ChangeSummary Totals, SourceReview[] Sources);
