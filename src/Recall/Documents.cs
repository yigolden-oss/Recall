using System.CommandLine;
using Recall.Core;
using Recall.Extraction;

namespace Recall;

internal static partial class Program
{
    private static void AddDocuments(RootCommand root)
    {
        var name = new Argument<string>("collection");
        var path = new Argument<string>("path");
        var id = new Argument<string>("document-id");
        var add = new Command("add", "Import a file or register and recursively import a folder") { name, path };
        add.SetAction(p => Run(true, store => Report(p, new Ingestion(store, new Extractor())
            .Add(store.Require(p.GetRequiredValue(name)), p.GetRequiredValue(path)))));
        var update = new Command("update", "Refresh a tracked file by path") { name, path };
        update.SetAction(p => Run(true, store => Report(p, new Ingestion(store, new Extractor())
            .Update(store.Require(p.GetRequiredValue(name)), p.GetRequiredValue(path)))));
        var remove = new Command("remove", "Remove a document from storage") { name, id };
        remove.SetAction(p => Run(true, store =>
        {
            store.RemoveDocument(store.Require(p.GetRequiredValue(name)).Id, p.GetRequiredValue(id));
            return 0;
        }));
        var list = new Command("list", "List stored document IDs, paths and revisions") { name };
        list.SetAction(p => Run(false, store =>
        {
            var documents = store.Documents([store.Require(p.GetRequiredValue(name)).Id]);
            if (p.GetValue(Json))
                WriteJson(documents);
            else
                foreach (var d in documents)
                    Console.WriteLine($"{d.DocumentId}\t{d.Path}\trev {d.Revision}\t{d.SourceId}");
            return 0;
        }));
        root.Add(add);
        root.Add(list);
        root.Add(update);
        root.Add(remove);
    }

    private static int Report(ParseResult p, Changes changes)
    {
        foreach (string message in changes.Diagnostics)
            Console.Error.WriteLine(message);
        if (p.GetValue(Json))
            WriteJson(changes);
        else
            Console.WriteLine($"added {changes.Added}, updated {changes.Updated}, missing {changes.Missing}, removed {changes.Removed}, " +
                $"unchanged {changes.Unchanged}, failed {changes.Failed}");
        return changes.Failed == 0 ? 0 : 1;
    }
}
