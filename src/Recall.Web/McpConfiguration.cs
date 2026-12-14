using System.Text.Json.Serialization;

namespace Recall.Web;

internal sealed record McpSettings([property: JsonPropertyName("RECALL_HOME")] string Home);
internal sealed record McpRunner(string Command, string[] Args, McpSettings Env);
internal sealed record McpServers(McpRunner Recall);
internal sealed record McpConfiguration(McpServers McpServers);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(McpConfiguration))]
internal partial class ConfigJson : JsonSerializerContext;
