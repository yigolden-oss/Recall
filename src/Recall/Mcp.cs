using System.CommandLine;
using System.Text.Json;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using Recall.Core;
using Recall.Embeddings;
using Recall.Search;
using Recall.Sqlite;

namespace Recall;

internal static class Mcp
{
    public static Command Command()
    {
        var collection = new Option<string[]>("--collection") { Description = "Allow this collection (repeatable)", Arity = ArgumentArity.OneOrMore };
        var all = new Option<bool>("--all") { Description = "Allow all collections existing at startup" };
        var command = new Command("mcp", "Serve read-only MCP tools over stdio") { collection, all };
        command.SetAction(async (p, ct) =>
        {
            try
            {
                var home = Workspace.Resolve(Environment.GetEnvironmentVariable("RECALL_HOME"));
                using var store = new Store(home, false);
                using var models = new Models(home);
                var session = new Session(store, new Retrieval(store, new Corpus(home), models), p.GetValue(collection) ?? [], p.GetValue(all));
                var options = new McpServerOptions
                {
                    ServerInfo = new() { Name = "recall", Version = "1.0.0" },
                    Handlers = new()
                    {
                        ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools }),
                        CallToolHandler = (request, _) =>
                        {
                            // The SDK can dispatch calls concurrently. One session owns one SQLite connection.
                            lock (session)
                            {
                                return ValueTask.FromResult(Call(session, request.Params!));
                            }
                        }
                    }
                };
                await using var server = McpServer.Create(new StdioServerTransport(options), options);
                await server.RunAsync(ct);
                return 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"recall: {e.Message}");
                return 1;
            }
        });
        return command;
    }

    private static Tool Define(string name, string description, string properties, string required = "") => new()
    {
        Name = name,
        Description = description,
        Annotations = new() { ReadOnlyHint = true, DestructiveHint = false, OpenWorldHint = false },
        InputSchema = JsonElement.Parse($$$"""
            {"type":"object","additionalProperties":false,"properties":{ {{{properties}}} },"required":[{{{required}}}]}
            """)
    };

    private const string Subset = "\"collections\":{\"type\":\"array\",\"minItems\":1,\"items\":{\"type\":\"string\"}}";
    private static readonly Tool[] Tools =
    [
        Define("list_collections", "List accessible collections and indexing status.", ""),
        Define("list_documents", "Page through documents in the session or a subset of collection names.", Subset + """
            ,"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":100}
            """),
        Define("search", "Search offline and return ranked passages with citations.", Subset + """
            ,"query":{"type":"string","minLength":1},"mode":{"type":"string","enum":["keyword","semantic","hybrid"]},
            "limit":{"type":"integer","minimum":1,"maximum":1000}
            """, "\"query\""),
        Define("get_document", "Read stored text by ID. Offsets and lengths count UTF-16 units.", """
            "documentId":{"type":"string"},"offset":{"type":"integer","minimum":0},"length":{"type":"integer","minimum":1,"maximum":32768}
            """, "\"documentId\""),
        Define("get_chunk", "Read a chunk and adjacent passages in the same document revision.", """
            "chunkId":{"type":"string"},"neighbors":{"type":"integer","minimum":0,"maximum":10}
            """, "\"chunkId\"")
    ];

    private static CallToolResult Call(Session session, CallToolRequestParams request)
    {
        try
        {
            IDictionary<string, JsonElement> args = request.Arguments ?? new Dictionary<string, JsonElement>();
            Tool tool = Tools.SingleOrDefault(t => t.Name == request.Name) ?? throw new ArgumentException("Unknown tool.");
            JsonElement properties = tool.InputSchema.GetProperty("properties");
            if (args.Keys.Any(k => !properties.TryGetProperty(k, out _)))
            {
                throw new ArgumentException("Unexpected argument.");
            }

            string Required(string name) => args.TryGetValue(name, out JsonElement v) && v.GetString() is string value
                ? value : throw new ArgumentException($"Supply {name}.");
            int Number(string name, int fallback) => args.TryGetValue(name, out JsonElement v) ? v.GetInt32() : fallback;
            string[]? subset = args.TryGetValue("collections", out JsonElement names)
                ? [.. names.EnumerateArray().Select(e => e.GetString() ?? "")] : null;
            object result = request.Name switch
            {
                "list_collections" => session.Collections(),
                "list_documents" => session.Documents(subset, Number("offset", 0), Number("limit", 50)),
                "search" => session.Search(subset, Required("query"), args.ContainsKey("mode") ? Required("mode") : null, Number("limit", 10)),
                "get_document" => session.Document(Required("documentId"), Number("offset", 0), Number("length", 4096)),
                "get_chunk" => session.Chunk(Required("chunkId"), Number("neighbors", 0)),
                _ => throw new ArgumentException("Unknown tool.")
            };
            JsonElement json = JsonSerializer.SerializeToElement(result, result.GetType(), Output.Default);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = json.GetRawText() }],
                StructuredContent = json.ValueKind == JsonValueKind.Object ? json : null
            };
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"recall: {e.Message}");
            string message = e is ArgumentException or InvalidOperationException ? e.Message : "Invalid arguments or unavailable stored data.";
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = message }] };
        }
    }
}
