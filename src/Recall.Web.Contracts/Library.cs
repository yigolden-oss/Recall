namespace Recall.Web.Contracts;

public sealed record WorkspaceView(CollectionView[] Collections, string Executable, string Home,
    string IndexStatus, string? ActiveModel, bool HybridAvailable, string? Reason);

public sealed record SourceView(string Id, string Name, bool Folder, string? ScanStatus);
public sealed record CollectionView(string Id, string Name, int Documents, int Pending, string IndexStatus, SourceView[] Sources);
public sealed record DocumentView(string DocumentId, string SourceId, string Path, string SourceName, string Title, int Revision,
    string Hash, string Processing)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayPath => SourceName == Path ? Path : $"{SourceName}/{Path}";
}
public sealed record DocumentList(DocumentView[] Documents, int Total, int? NextOffset);
public sealed record DocumentSlice(DocumentView Document, int Offset, int Length, int TotalLength, string Content);

public sealed record SearchRequest(string Query, string? Mode = null, int Limit = 10);
public sealed record Hits(string Mode, Hit[] Results, string? Reason, bool Incomplete);
public sealed record Hit(string Collection, string DocumentId, string ChunkId, string Path, int Revision, string? Heading,
    int? Page, int? FirstLine, int? LastLine, int Start, int End, string Content, string SourceId, string SourceName);
public sealed record PassageContext(Hit Chunk, Hit[] Before, Hit[] After);
