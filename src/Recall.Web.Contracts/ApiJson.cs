using System.Text.Json.Serialization;

namespace Recall.Web.Contracts;

public sealed record Access(string WorkspaceId, string Mode);
public sealed record ApiError(string Code, string Message);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(Access))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(WorkspaceView))]
[JsonSerializable(typeof(CollectionView))]
[JsonSerializable(typeof(DocumentList))]
[JsonSerializable(typeof(DocumentSlice))]
[JsonSerializable(typeof(SearchRequest))]
[JsonSerializable(typeof(Hits))]
[JsonSerializable(typeof(Hit))]
[JsonSerializable(typeof(PassageContext))]
[JsonSerializable(typeof(CreateCollection))]
[JsonSerializable(typeof(AddSource))]
[JsonSerializable(typeof(UpdateFile))]
[JsonSerializable(typeof(OperationView))]
[JsonSerializable(typeof(PreviewRequest))]
[JsonSerializable(typeof(SyncRequest))]
[JsonSerializable(typeof(SyncReview))]
[JsonSerializable(typeof(ModelView[]))]
[JsonSerializable(typeof(ModelCatalog))]
[JsonSerializable(typeof(InstallModel))]
[JsonSerializable(typeof(DownloadModel))]
public partial class ApiJson : JsonSerializerContext;
