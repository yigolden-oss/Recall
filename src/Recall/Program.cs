using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;

using Recall.Core;
using Recall.Embeddings;
using Recall.Search;
using Recall.Sqlite;

namespace Recall;

internal static partial class Program
{
    private static readonly Option<bool> Json = new("--json") { Description = "Print machine-readable JSON", Recursive = true };

    public static async Task<int> Main(string[] args)
    {
        var root = new RootCommand("Recall — local document search and MCP server") { Json, CollectionCommands() };
        AddDocuments(root);
        AddSearch(root);
        root.Add(ModelCommands());
        root.Add(WorkspaceCommands());
        root.Add(Mcp.Command());
        Command serve = Web.Serve.Command();
        root.Add(serve);
        ParseResult parsed = root.Parse(args);
        // Let the web host handle signals and wait for accepted writes. The
        // default CLI termination timeout would truncate a long import.
        return parsed.CommandResult.Command == serve
            ? await parsed.InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = null })
            : await parsed.InvokeAsync();
    }

    private static Command CollectionCommands()
    {
        var group = new Command("collection", "Manage collections");
        var name = new Argument<string>("name");
        var create = new Command("create", "Create a collection") { name };
        create.SetAction(p => Run(true, store =>
        {
            Print(p, store.CreateCollection(p.GetRequiredValue(name)));
            return 0;
        }));
        var list = new Command("list", "List collections and indexing status");
        list.SetAction(p => Run(false, store =>
        {
            Collection[] items = new Retrieval(store, new Corpus(store.Home)).Collections();
            if (p.GetValue(Json))
            {
                WriteJson(items);
            }
            else
            {
                foreach (Collection item in items)
                {
                    Print(p, item);
                }
            }

            return 0;
        }));
        var info = new Command("info", "Show collection and sources") { name };
        info.SetAction(p => Run(false, store =>
        {
            Print(p, new Retrieval(store, new Corpus(store.Home)).Collections().Require(p.GetRequiredValue(name)));
            return 0;
        }));
        var yes = new Option<bool>("--yes", "-y") { Description = "Confirm removal without prompting" };
        var remove = new Command("remove", "Delete stored documents and their collection, leaving sources intact") { name, yes };
        remove.SetAction(p => Run(true, store =>
        {
            Collection collection = store.Require(p.GetRequiredValue(name));
            if (!p.GetValue(yes))
            {
                Console.Error.Write($"Remove '{collection.Name}' and {collection.Documents} stored documents? [y/N] ");
                if (Console.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes"))
                {
                    throw new OperationCanceledException("Removal cancelled.");
                }
            }
            store.Remove(collection);
            return 0;
        }));
        group.Add(create);
        group.Add(list);
        group.Add(info);
        group.Add(remove);
        var reindex = new Command("reindex", "Rebuild the shared index from stored documents") { name };
        reindex.SetAction(p => Run(true, (store, models) =>
        {
            store.Require(p.GetRequiredValue(name));
            new Indexing(store, new Corpus(store.Home), models).Rebuild();
            return 0;
        }));
        group.Add(reindex);
        AddArchives(group, true);
        return group;
    }

    private static int Run(bool write, Func<Store, int> action) => Run(write, (store, _) => action(store));

    private static int Run(bool write, Func<Store, Models, int> action, bool dryRun = false)
    {
        try
        {
            var home = Workspace.Resolve(Environment.GetEnvironmentVariable("RECALL_HOME"));
            using IDisposable? writer = write ? home.LockWriter() : null;
            using FileStream? guard = dryRun && File.Exists(home.Database)
                ? Workspace.OpenLock(Path.Combine(home.Home, "writer.lock"), false, false) : null;
            using var models = new Models(home);
            using var store = new Store(home, write, write ? models.Initial : null, snapshot: dryRun);
            int status = action(store, models);
            if (write)
            {
                new Indexing(store, new Corpus(home), models).Drain();
            }

            if (write && store.State().Pending != 0)
            {
                Console.Error.WriteLine("Indexing incomplete.");
                return 1;
            }
            return status;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"recall: {e.Message}");
            return 1;
        }
    }

    private static void Print(ParseResult p, Collection item)
    {
        if (p.GetValue(Json))
        {
            WriteJson(item);
        }
        else
        {
            string status = item.IndexStatus switch
            {
                "missing" => "index missing, run collection reindex",
                "pending" => $"{item.Pending} pending",
                _ => "indexed"
            };
            Console.WriteLine($"{item.Name}\t{item.Id}\t{item.Documents} documents\t{status}");
            foreach (Source source in item.Sources)
            {
                Console.WriteLine($"  {source.Id}\t{source.Name}\t{(source.Folder ? "folder" : "file")}\t{source.ScanStatus}");
            }
        }
    }

    private static void WriteJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, typeof(T), Output.Default));
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Collection))]
[JsonSerializable(typeof(Collection[]))]
[JsonSerializable(typeof(Changes))]
[JsonSerializable(typeof(Transfer.TransferResult))]
[JsonSerializable(typeof(Document[]))]
[JsonSerializable(typeof(SearchResult))]
[JsonSerializable(typeof(CollectionSummary[]))]
[JsonSerializable(typeof(DocumentRange))]
[JsonSerializable(typeof(DocumentPage))]
[JsonSerializable(typeof(Context))]
[JsonSerializable(typeof(Embeddings.ModelInfo[]))]
internal partial class Output : JsonSerializerContext;
