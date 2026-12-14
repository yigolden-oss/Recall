using System.CommandLine;

using Recall.Core;
using Recall.Search;

namespace Recall;

internal static partial class Program
{
    private static void AddSearch(RootCommand root)
    {
        var name = new Argument<string>("collection");
        var query = new Argument<string>("query");
        var mode = new Option<string>("--mode") { Description = "keyword, semantic or hybrid" };
        var limit = new Option<int>("--limit") { DefaultValueFactory = _ => 10, Description = "Maximum results (1–1000)" };
        var search = new Command("search", "Search stored documents offline") { name, query, mode, limit };
        search.SetAction(p => Run(p, false, (store, models, progress) =>
        {
            progress.Report?.Invoke(new("Searching documents"));
            var service = new Retrieval(store, new Corpus(store.Home), models);
            SearchResult result = service.Search([store.Require(p.GetRequiredValue(name)).Id],
                p.GetRequiredValue(query), p.GetValue(mode), p.GetValue(limit));
            return new(output =>
            {
                if (p.GetValue(Json))
                {
                    output.WriteJson(result);
                }
                else
                {
                    output.Out.WriteLine($"{result.Mode} {result.Reason}");
                    if (result.Incomplete)
                    {
                        output.Error.WriteLine("Indexing incomplete. Run recall collection reindex <name>.");
                    }

                    foreach (Citation c in result.Results)
                    {
                        string location = c.Page == null ? $"lines {c.FirstLine}–{c.LastLine}" : $"page {c.Page}";
                        output.Out.WriteLine($"{c.SourceName} / {c.Path} ({location}) {c.Heading} [{c.DocumentId} {c.ChunkId}]\n{c.Content}\n");
                    }
                }
            });
        }));
        root.Add(search);
    }
}
