using System.CommandLine;

using Recall.Core;
using Recall.Embeddings;
using Recall.Search;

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
        var directory = new Argument<string>("directory");
        var install = new Command("install", "Validate and install a local model directory") { directory };
        install.SetAction(p => Install(p, models => models.Install(p.GetRequiredValue(directory))));
        var download = new Command("download", "Download multilingual-e5-small@int8-v1 or multilingual-e5-small@fp32-v1") { key };
        download.SetAction(p => Install(p, models => Download.Install(models, p.GetRequiredValue(key))));
        var remove = new Command("remove", "Remove an inactive user package") { key };
        remove.SetAction(p => Run(true, (store, models) =>
        {
            models.Remove(p.GetRequiredValue(key), store.State().Profile);
            return 0;
        }));
        var use = new Command("use", "Rebuild all collections offline and activate a model") { key };
        use.SetAction(p => Run(true, (store, models) =>
        {
            Package package = models.Find(p.GetRequiredValue(key));
            new Indexing(store, new Corpus(store.Home), models).Rebuild(package.Profile);
            if (p.GetValue(Json))
            {
                WriteJson(models.List(store.State(), package.Key));
            }
            else
            {
                Console.WriteLine($"Active: {package.Key} ({package.Profile.Fingerprint})");
            }

            return 0;
        }));
        group.Add(use);
        group.Add(install);
        group.Add(download);
        group.Add(remove);
        group.Add(list);
        group.Add(info);
        return group;
    }

    private static int Install(ParseResult p, Func<Models, Package> action) => Run(true, (store, models) =>
    {
        Package package = action(models);
        if (p.GetValue(Json))
        {
            WriteJson(models.List(store.State(), package.Key));
        }
        else
        {
            Console.WriteLine($"Installed {package.Key}. Run recall model use {package.Key} to activate.");
        }

        return 0;
    });

    private static int ShowModels(ParseResult p, string? key) => Run(false, (store, models) =>
    {
        ModelInfo[] items = models.List(store.State(), key, new Retrieval(store, new Corpus(store.Home)).IndexMissing);
        if (p.GetValue(Json))
        {
            WriteJson(items);
        }
        else
        {
            if (items.Length == 0)
            {
                Console.WriteLine("No models installed. Keyword search is available.");
            }

            foreach (ModelInfo item in items)
            {
                string dimensions = item.Dimensions is { } n ? $"{n} dimensions" : "unknown dimensions";
                string status = item.Active ? $"active, index {item.IndexStatus}" : "inactive";
                Console.WriteLine($"{item.Key}\t{item.Source}\t{dimensions}\t{status}");
                Console.WriteLine($"  {item.Validation}  {item.Fingerprint}");
                if (key != null)
                {
                    Console.WriteLine($"  {item.Directory}\n  adapter: {item.Manifest?.Adapter}, compatible: {item.Compatible}");
                }
            }
        }
        return 0;
    });
}
