namespace Recall.Web.Contracts;

public sealed record CreateCollection(string Name);
public sealed record AddSource(string Path, bool? Folder = null);
public sealed record ChangeSummary(int Added, int Updated, int Missing, int Removed, int Unchanged, int Failed, string[] Diagnostics);
public sealed record OperationView(string Id, string StatusUrl, string Target, string Phase, string Status, long ElapsedMs,
    string? CollectionId = null, string? DocumentId = null, int? Revision = null, string? IndexStatus = null,
    ChangeSummary? Changes = null, ApiError? Error = null);
