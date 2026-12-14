using System.CommandLine;
using Recall.Embeddings;

namespace Recall;

internal static partial class Program
{
    private static Command ModelCommands()
    {
        var group = new Command("model", "Manage local embedding packages");
        var key = new Argument<string>("id@revision");
        var list = new Command("list", "List local packages");
        list.SetAction(p => ShowModels(p, null));
        var info = new Command("info", "Inspect a model revision") { key };
        info.SetAction(p => ShowModels(p, p.GetRequiredValue(key)));
        group.Add(list);
        group.Add(info);
        return group;
    }

    private static int ShowModels(ParseResult p, string? key) => Run(false, store =>
    {
        using var models = new Models(store.Home);
        var items = models.List(store.State(), key);
        if (p.GetValue(Json))
            WriteJson(items);
        else
        {
            if (items.Length == 0)
                Console.WriteLine("No models installed. Keyword search is available.");
            foreach (var item in items)
            {
                Console.WriteLine($"{item.Key}\t{item.Source}\t{item.Dimensions} dimensions\t{(item.Active ? "active" : "inactive")}\t{item.IndexStatus}");
                Console.WriteLine($"  {item.Validation}  {item.Fingerprint}");
                if (key != null)
                    Console.WriteLine($"  {item.Directory}\n  adapter: {item.Manifest?.Adapter}, compatible: {item.Compatible}");
            }
        }
        return 0;
    });
}
