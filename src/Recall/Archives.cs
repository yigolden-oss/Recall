using System.CommandLine;

using Recall.Core;
using Recall.Transfer;

namespace Recall;

internal static partial class Program
{
    private static Command WorkspaceCommands()
    {
        var group = new Command("workspace", "Transfer a complete Recall workspace");
        AddArchives(group, false);
        return group;
    }

    private static void AddArchives(Command group, bool scoped)
    {
        var collection = new Argument<string>("collection");
        var output = new Option<string>("--output", "-o") { Required = true, Description = "New .recall archive path" };
        var models = new Option<bool>("--include-models") { Description = "Include the active model package, if selected" };
        var export = new Command("export", scoped ? "Share a single collection" : "Save all collections, indexes and local models") { output };
        if (scoped)
        {
            export.Add(collection);
            export.Add(models);
        }
        export.SetAction(p => TransferArchive(p, "Exported", home => ArchiveService.Export(home, p.GetRequiredValue(output),
            scoped ? p.GetRequiredValue(collection) : null, scoped && p.GetValue(models))));

        var archive = new Argument<string>("archive") { Description = "Trusted .recall archive path" };
        var name = new Option<string>("--name") { Description = "Import under a new collection name" };
        var import = new Command("import", scoped ? "Add a new collection and index it locally" : "Restore into an empty workspace") { archive };
        if (scoped)
        {
            import.Add(name);
        }
        import.SetAction(p => TransferArchive(p, "Imported", home => ArchiveService.Import(home, p.GetRequiredValue(archive),
            scoped ? "collection" : "workspace", scoped ? p.GetValue(name) : null)));
        group.Add(export);
        group.Add(import);
    }

    private static int TransferArchive(ParseResult p, string action, Func<Workspace, TransferResult> transfer)
    {
        try
        {
            TransferResult result = transfer(Workspace.Resolve(Environment.GetEnvironmentVariable("RECALL_HOME")));
            if (p.GetValue(Json))
            {
                WriteJson(result);
            }
            else
            {
                string subject = result.Collection == null ? $"workspace ({result.Collections} collections)" : $"collection '{result.Collection}'";
                Console.WriteLine($"{action} {subject}, {result.Documents} documents, {result.Models.Length} models. {result.Archive}");
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"recall: {e.Message}");
            return 1;
        }
    }
}
