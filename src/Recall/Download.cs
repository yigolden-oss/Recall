using Recall.Embeddings;

namespace Recall;

// This is the only command that may initiate network access.
internal static class Download
{
    private const string BaseUrl = "https://huggingface.co/Xenova/multilingual-e5-small/resolve/761b726dd34fb83930e26aab4e9ac3899aa1fa78/";

    // Pinned graph and tokenizer transfer sizes. Listing the catalog must stay offline.
    internal static readonly IReadOnlyDictionary<string, (string Graph, long Bytes)> Catalog =
        new Dictionary<string, (string, long)>
        {
            ["multilingual-e5-small@int8-v1"] = ("onnx/model_int8.onnx", 118054593 + 17082730),
            ["multilingual-e5-small@fp32-v1"] = ("onnx/model.onnx", 470268533 + 17082730)
        };

    public static Package Install(Models models, string key)
    {
        if (!Catalog.TryGetValue(key, out (string Graph, long Bytes) entry))
        {
            throw new ArgumentException($"Catalog revisions: {string.Join(", ", Catalog.Keys)}.");
        }
        string revision = ModelKey.Parse(key).Revision;
        return models.Stage(stage =>
        {
            CopyResource(revision + ".json", Path.Combine(stage, "manifest.json"));
            CopyResource("LICENSE", Path.Combine(stage, "LICENSE"));
            var manifest = Manifest.Read(stage);
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            Fetch(client, entry.Graph, Path.Combine(stage, manifest.Graph));
            Fetch(client, "tokenizer.json", Path.Combine(stage, manifest.Tokenizer));
        });
    }

    private static void CopyResource(string name, string path)
    {
        using Stream resource = typeof(Download).Assembly.GetManifestResourceStream("catalog/" + name)
            ?? throw new FileNotFoundException($"Missing catalog resource {name}.");
        using FileStream output = File.Create(path);
        resource.CopyTo(output);
    }

    private static void Fetch(HttpClient client, string relative, string destination)
    {
        Console.Error.WriteLine($"Downloading {relative}…");
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + relative);
        using HttpResponseMessage response = client.Send(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        using Stream input = response.Content.ReadAsStream();
        using FileStream output = File.Create(destination);
        input.CopyTo(output);
    }
}
