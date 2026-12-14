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
        install.SetAction(p => Install(p, (models, report) => models.Install(p.GetRequiredValue(directory), report)));
        var download = new Command("download", "Download " + string.Join(", ", Download.Catalog.Keys)) { key };
        download.SetAction(p => Install(p, (models, report) => Download.Install(models, p.GetRequiredValue(key), report)));
        var remove = new Command("remove", "Remove an inactive user package") { key };
        remove.SetAction(p => Run(p, true, (store, models, progress) =>
        {
            progress.Report?.Invoke(new("Removing model"));
            models.Remove(p.GetRequiredValue(key), store.State().Profile);
            return default;
        }));
        var use = new Command("use", "Rebuild all collections offline and activate a model") { key };
        use.SetAction(p => Run(p, true, (store, models, progress) =>
        {
            progress.Report?.Invoke(new("Validating model activation"));
            Package package = models.Find(p.GetRequiredValue(key));
            new Indexing(store, new Corpus(store.Home), models, progress.Report).Rebuild(package.Profile);
            return PackageResult(p, package, store.State(), models, $"Active: {package.Key} ({package.Profile.Fingerprint})");
        }));
        group.Add(use);
        group.Add(install);
        group.Add(download);
        group.Add(remove);
        group.Add(list);
        group.Add(info);
        return group;
    }

    private static int Install(ParseResult p, Func<Models, Action<OperationProgress>?, Package> action) => Run(p, true, (store, models, progress) =>
    {
        Package package = action(models, progress.Report);
        return PackageResult(p, package, store.State(), models, $"Installed {package.Key}. Run recall model use {package.Key} to activate.");
    });

    private static Result PackageResult(ParseResult p, Package package, IndexState state, Models models, string message)
    {
        if (!p.GetValue(Json))
        {
            return new(output => output.Out.WriteLine(message));
        }
        ModelInfo[] items = models.List(state, package.Key);
        return new(output => output.WriteJson(items));
    }

    private static int ShowModels(ParseResult p, string? key) => Run(p, false, (store, models, progress) =>
    {
        progress.Report?.Invoke(new("Inspecting models"));
        ModelInfo[] items = models.List(store.State(), key, new Retrieval(store, new Corpus(store.Home)).IndexMissing);
        return new(output =>
        {
            if (p.GetValue(Json))
            {
                output.WriteJson(items);
            }
            else
            {
                if (items.Length == 0)
                {
                    output.Out.WriteLine("No models installed. Keyword search is available.");
                }

                foreach (ModelInfo item in items)
                {
                    string dimensions = item.Dimensions is { } n ? $"{n} dimensions" : "unknown dimensions";
                    string status = item.Active ? $"active, index {item.IndexStatus}" : "inactive";
                    output.Out.WriteLine($"{item.Key}\t{item.Source}\t{dimensions}\t{status}");
                    output.Out.WriteLine($"  {item.Validation}  {item.Fingerprint}");
                    if (key != null)
                    {
                        output.Out.WriteLine($"  {item.Directory}\n  adapter: {item.Manifest?.Adapter}, compatible: {item.Compatible}");
                    }
                }
            }
        });
    });
}
