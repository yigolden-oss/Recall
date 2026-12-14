using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text.Json.Serialization;

using Recall.Core;
using Recall.Embeddings;
using Recall.Progress;
using Recall.Search;
using Recall.Sqlite;

namespace Recall;

internal static partial class Program
{
    private static readonly Option<bool> Json = new("--json") { Description = "Print machine-readable JSON", Recursive = true };

    private static readonly Option<string[]> ProgressMode = new("--progress")
    {
        Description = "Show temporary progress on stdout after one second. Auto skips CI. Always can override CI. All modes stay silent with --json or any redirected stream.",
        Arity = ArgumentArity.OneOrMore,
        AllowMultipleArgumentsPerToken = false,
        HelpName = "auto|always|never",
        Validators =
        {
            // AcceptOnlyFromAmong skips recognized switches consumed as a value.
            result =>
            {
                if (result.Tokens.Count < result.IdentifierTokenCount)
                {
                    result.AddError("Supply a value after each --progress.");
                }
                foreach (Token token in result.Tokens)
                {
                    if (token.Value is not ("auto" or "always" or "never"))
                    {
                        result.AddError($"Invalid --progress value '{token.Value}'. Use auto, always or never.");
                    }
                }
            }
        },
        DefaultValueFactory = _ => ["auto"],
        Recursive = true
    };

    private static CommandProgress StartProgress(ParseResult p)
    {
        string[] modes = p.GetRequiredValue(ProgressMode);
        return new(modes.Contains("never") ? "never" : modes[^1], p.GetValue(Json));
    }

    public static async Task<int> Main(string[] args)
    {
        var root = new RootCommand("Recall — local document search and MCP server") { Json, ProgressMode, CollectionCommands() };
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
        create.SetAction(p => Run(p, true, (store, _, progress) =>
        {
            progress.Report?.Invoke(new("Creating collection"));
            Collection item = store.CreateCollection(p.GetRequiredValue(name));
            return new(output => Print(output, p, item));
        }));
        var list = new Command("list", "List collections and indexing status");
        list.SetAction(p => Run(p, false, (store, _, progress) =>
        {
            progress.Report?.Invoke(new("Listing collections"));
            Collection[] items = new Retrieval(store, new Corpus(store.Home)).Collections();
            return new(output =>
            {
                if (p.GetValue(Json))
                {
                    output.WriteJson(items);
                }
                else
                {
                    foreach (Collection item in items)
                    {
                        Print(output, p, item);
                    }
                }
            });
        }));
        var info = new Command("info", "Show collection and sources") { name };
        info.SetAction(p => Run(p, false, (store, _, progress) =>
        {
            progress.Report?.Invoke(new("Reading collection"));
            Collection item = new Retrieval(store, new Corpus(store.Home)).Collections().Require(p.GetRequiredValue(name));
            return new(output => Print(output, p, item));
        }));
        var yes = new Option<bool>("--yes", "-y") { Description = "Confirm removal without prompting" };
        var remove = new Command("remove", "Delete stored documents and their collection, leaving sources intact") { name, yes };
        remove.SetAction(p => Run(p, true, (store, _, progress) =>
        {
            Collection collection = store.Require(p.GetRequiredValue(name));
            if (!p.GetValue(yes))
            {
                progress.Confirm(() =>
                {
                    using var prompt = new CommandOutput();
                    prompt.Error.Write($"Remove '{collection.Name}' and {collection.Documents} stored documents? [y/N] ");
                    if (prompt.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes"))
                    {
                        throw new OperationCanceledException("Removal cancelled.");
                    }
                });
            }
            progress.Report?.Invoke(new("Removing collection"));
            store.Remove(collection);
            return default;
        }));
        group.Add(create);
        group.Add(list);
        group.Add(info);
        group.Add(remove);
        var reindex = new Command("reindex", "Rebuild the shared index from stored documents across all collections") { name };
        reindex.SetAction(p => Run(p, true, (store, models, progress) =>
        {
            store.Require(p.GetRequiredValue(name));
            new Indexing(store, new Corpus(store.Home), models, progress.Report).Rebuild();
            return default;
        }));
        group.Add(reindex);
        AddArchives(group, true);
        return group;
    }

    private readonly record struct Result(Action<CommandOutput>? Print, int Status = 0);

    private static int Run(ParseResult p, bool write, Func<Store, Models, CommandProgress, Result> action, bool dryRun = false)
    {
        using var output = new CommandOutput();
        try
        {
            Result result;
            Exception? indexingError = null;
            using (CommandProgress progress = StartProgress(p))
            {
                var home = Workspace.Resolve(Environment.GetEnvironmentVariable("RECALL_HOME"));
                using IDisposable? writer = write ? home.LockWriter() : null;
                using FileStream? guard = dryRun && File.Exists(home.Database)
                    ? Workspace.OpenLock(Path.Combine(home.Home, "writer.lock"), false, false) : null;
                using var models = new Models(home);
                using var store = new Store(home, write, write ? models.Initial : null, snapshot: dryRun);
                result = action(store, models, progress);
                if (write)
                {
                    try
                    {
                        Drain(store, models, progress.Report);
                    }
                    catch (Exception error)
                    {
                        indexingError = error;
                    }
                }
            }

            // Preserve partial imports and their diagnostics even when the index failed.
            result.Print?.Invoke(output);
            if (indexingError != null)
            {
                output.Error.WriteLine($"recall: Indexing failed. Saved changes remain in the workspace. {indexingError.Message}");
                return 1;
            }
            return result.Status;
        }
        catch (Exception e)
        {
            output.Error.WriteLine($"recall: {e.Message}");
            return 1;
        }
    }

    internal static void Drain(Store store, Models models, Action<OperationProgress>? progress)
    {
        new Indexing(store, new Corpus(store.Home), models, progress).Drain();
        if (store.State().Pending != 0)
        {
            throw new InvalidOperationException("Indexing incomplete.");
        }
    }

    private static void Print(CommandOutput output, ParseResult p, Collection item)
    {
        if (p.GetValue(Json))
        {
            output.WriteJson(item);
        }
        else
        {
            string status = item.IndexStatus switch
            {
                "missing" => "index missing, run collection reindex",
                "pending" => $"{item.Pending} pending",
                _ => "indexed"
            };
            output.Out.WriteLine($"{item.Name}\t{item.Id}\t{item.Documents} documents\t{status}");
            foreach (Source source in item.Sources)
            {
                output.Out.WriteLine($"  {source.Id}\t{source.Name}\t{(source.Folder ? "folder" : "file")}\t{source.ScanStatus}");
            }
        }
    }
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
