using System.Text.Json.Serialization;

namespace Recall.Web.Contracts;

public sealed record Access(string WorkspaceId, string Mode);
public sealed record ApiError(string Code, string Message);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(Access))]
[JsonSerializable(typeof(ApiError))]
public partial class ApiJson : JsonSerializerContext;
