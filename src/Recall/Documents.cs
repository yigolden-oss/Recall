using System.CommandLine;

using Recall.Core;
using Recall.Extraction;

namespace Recall;

internal static partial class Program
{
    internal static Ingestion Ingest(IStore store, IModels models, Action<Changes>? progress = null)
        => new(store, new Extractor(), store.State().Profile is { } active ? models.Resolve(active) : null, progress);

    private static void AddDocuments(RootCommand root)
    {
        var name = new Argument<string>("collection");
        var path = new Argument<string>("path");
        var id = new Argument<string>("document-id");
        var source = new Option<string>("--source") { Description = "Logical source name within this collection" };
        var document = new Option<string>("--document-id") { Description = "Select an exact document for an update" };
        var add = new Command("add", "Import a file or register and recursively import a folder") { name, path, source };
        add.SetAction(p => Run(true, (store, models) => Report(p, Ingest(store, models)
            .Add(store.Require(p.GetRequiredValue(name)), p.GetRequiredValue(path), p.GetValue(source)))));
        var update = new Command("update", "Refresh one stored document from a local file") { name, path, source, document };
        update.SetAction(p => Run(true, (store, models) => Report(p, Ingest(store, models)
            .Update(store.Require(p.GetRequiredValue(name)), p.GetRequiredValue(path), p.GetValue(source), p.GetValue(document)))));
        var remove = new Command("remove", "Remove a document from storage") { name, id };
        remove.SetAction(p => Run(true, store =>
        {
            store.RemoveDocument(store.Require(p.GetRequiredValue(name)).Id, p.GetRequiredValue(id));
            return 0;
        }));
        var list = new Command("list", "List stored document IDs, paths and revisions") { name };
        list.SetAction(p => Run(false, store =>
        {
            Document[] documents = store.Documents([store.Require(p.GetRequiredValue(name)).Id]);
            if (p.GetValue(Json))
            {
                WriteJson(documents);
            }
            else
            {
                foreach (Document d in documents)
                {
                    Console.WriteLine($"{d.DocumentId}\t{d.SourceName} / {d.Path}\trev {d.Revision}\t{d.SourceId}");
                }
            }

            return 0;
        }));
        var dryRun = new Option<bool>("--dry-run") { Description = "Preview changes without writing or recovering pending work" };
        var prune = new Option<bool>("--prune") { Description = "Remove missing files from fully scanned sources" };
        var sync = new Command("sync", "Synchronize one folder source from a local path") { name, path, source, dryRun, prune };
        sync.SetAction(p => Run(!p.GetValue(dryRun), (store, models) => Report(p, Ingest(store, models)
            .Sync(store.Require(p.GetRequiredValue(name)), p.GetRequiredValue(path), p.GetValue(dryRun), p.GetValue(prune), p.GetValue(source))),
            dryRun: p.GetValue(dryRun)));
        root.Add(sync);
        root.Add(add);
        root.Add(list);
        root.Add(update);
        root.Add(remove);
    }

    private static int Report(ParseResult p, Changes changes)
    {
        foreach (string message in changes.Diagnostics)
        {
            Console.Error.WriteLine(message);
        }

        if (p.GetValue(Json))
        {
            WriteJson(changes);
        }
        else
        {
            Console.WriteLine($"added {changes.Added}, updated {changes.Updated}, missing {changes.Missing}, removed {changes.Removed}, " +
                $"unchanged {changes.Unchanged}, failed {changes.Failed}");
        }

        return changes.Failed == 0 ? 0 : 1;
    }
}
