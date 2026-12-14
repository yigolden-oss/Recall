using System.CommandLine;

using Recall.Core;
using Recall.Extraction;

namespace Recall;

internal static partial class Program
{
    internal static Ingestion Ingest(IStore store, IModels models, Action<OperationProgress>? progress = null)
    {
        Profile? active = store.State().Profile;
        if (active != null)
        {
            progress?.Invoke(new("Loading model"));
        }
        return new(store, new Extractor(), active == null ? null : models.Resolve(active), progress);
    }

    private static void AddDocuments(RootCommand root)
    {
        var name = new Argument<string>("collection");
        var path = new Argument<string>("path");
        var id = new Argument<string>("document-id");
        var source = new Option<string>("--source") { Description = "Logical source name within this collection" };
        var document = new Option<string>("--document-id") { Description = "Select an exact document for an update" };
        var add = new Command("add", "Import a file or register and recursively import a folder") { name, path, source };
        add.SetAction(p => Run(p, true, (store, models, progress) => Report(p, Ingest(store, models, progress.Report)
            .Add(store.Require(p.GetRequiredValue(name)), p.GetRequiredValue(path), p.GetValue(source)))));
        var update = new Command("update", "Refresh one stored document from a local file") { name, path, source, document };
        update.SetAction(p => Run(p, true, (store, models, progress) => Report(p, Ingest(store, models, progress.Report)
            .Update(store.Require(p.GetRequiredValue(name)), p.GetRequiredValue(path), p.GetValue(source), p.GetValue(document)))));
        var remove = new Command("remove", "Remove a document from storage") { name, id };
        remove.SetAction(p => Run(p, true, (store, _, progress) =>
        {
            progress.Report?.Invoke(new("Removing document"));
            store.RemoveDocument(store.Require(p.GetRequiredValue(name)).Id, p.GetRequiredValue(id));
            return default;
        }));
        var list = new Command("list", "List stored document IDs, paths and revisions") { name };
        list.SetAction(p => Run(p, false, (store, _, progress) =>
        {
            progress.Report?.Invoke(new("Listing documents"));
            Document[] documents = store.Documents([store.Require(p.GetRequiredValue(name)).Id]);
            return new(output =>
            {
                if (p.GetValue(Json))
                {
                    output.WriteJson(documents);
                }
                else
                {
                    foreach (Document d in documents)
                    {
                        output.Out.WriteLine($"{d.DocumentId}\t{d.SourceName} / {d.Path}\trev {d.Revision}\t{d.SourceId}");
                    }
                }
            });
        }));
        var dryRun = new Option<bool>("--dry-run") { Description = "Preview changes without writing or recovering pending work" };
        var prune = new Option<bool>("--prune") { Description = "Remove missing files from fully scanned sources" };
        var sync = new Command("sync", "Synchronize one folder source from a local path") { name, path, source, dryRun, prune };
        sync.SetAction(p => Run(p, !p.GetValue(dryRun), (store, models, progress) => Report(p, Ingest(store, models, progress.Report)
            .Sync(store.Require(p.GetRequiredValue(name)), p.GetRequiredValue(path), p.GetValue(dryRun), p.GetValue(prune), p.GetValue(source))),
            dryRun: p.GetValue(dryRun)));
        root.Add(sync);
        root.Add(add);
        root.Add(list);
        root.Add(update);
        root.Add(remove);
    }

    private static Result Report(ParseResult p, Changes changes)
        => new(output => Print(output, p, changes), changes.Failed == 0 ? 0 : 1);

    private static void Print(CommandOutput output, ParseResult p, Changes changes)
    {
        foreach (string message in changes.Diagnostics)
        {
            output.Error.WriteLine(message);
        }

        if (p.GetValue(Json))
        {
            output.WriteJson(changes);
        }
        else
        {
            output.Out.WriteLine($"added {changes.Added}, updated {changes.Updated}, missing {changes.Missing}, removed {changes.Removed}, " +
                $"unchanged {changes.Unchanged}, failed {changes.Failed}");
        }
    }
}
