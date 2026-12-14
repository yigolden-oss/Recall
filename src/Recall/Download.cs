using Recall.Core;
using Recall.Embeddings;

namespace Recall;

// This is the only command that may initiate network access.
internal static class Download
{
    private const string E5Url = "https://huggingface.co/Xenova/multilingual-e5-small/resolve/761b726dd34fb83930e26aab4e9ac3899aa1fa78/";

    private const string QwenUrl = "https://huggingface.co/onnx-community/Qwen3-Embedding-0.6B-ONNX/resolve/c25a394dd583836952667c12f008335071b3f43d/";

    internal sealed record Entry(string BaseUrl, string Graph, long Bytes, string ManifestFile, string License = "LICENSE");

    // Pinned graph and tokenizer transfer sizes. Listing the catalog must stay offline.
    internal static readonly IReadOnlyDictionary<string, Entry> Catalog =
        new Dictionary<string, Entry>
        {
            ["multilingual-e5-small@int8-v1"] = new(E5Url, "onnx/model_int8.onnx", 118054593 + 17082730, "int8-v1.json"),
            ["multilingual-e5-small@fp32-v1"] = new(E5Url, "onnx/model.onnx", 470268533 + 17082730, "fp32-v1.json"),
            ["qwen3-embedding-0.6b@int8-v1"] = new(QwenUrl, "onnx/model_int8.onnx", 613527539 + 11423705, "qwen3-int8-v1.json", "QWEN-LICENSE")
        };

    public static Package Install(Models models, string key, Action<OperationProgress>? progress = null)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        return Install(models, key, progress, client);
    }

    internal static Package Install(Models models, string key, Action<OperationProgress>? progress, HttpClient client)
    {
        if (!Catalog.TryGetValue(key, out Entry? entry))
        {
            throw new ArgumentException($"Catalog revisions: {string.Join(", ", Catalog.Keys)}.");
        }
        var transfer = new ByteProgress("Downloading model", entry.Bytes, progress);
        return models.Stage(stage =>
        {
            CopyResource(entry.ManifestFile, Path.Combine(stage, "manifest.json"));
            CopyResource(entry.License, Path.Combine(stage, "LICENSE"));
            var manifest = Manifest.Read(stage);
            Fetch(client, entry.BaseUrl + entry.Graph, Path.Combine(stage, manifest.Graph), transfer);
            Fetch(client, entry.BaseUrl + "tokenizer.json", Path.Combine(stage, manifest.Tokenizer), transfer);
        }, progress);
    }

    private static void CopyResource(string name, string path)
    {
        using Stream resource = typeof(Download).Assembly.GetManifestResourceStream("catalog/" + name)
            ?? throw new FileNotFoundException($"Missing catalog resource {name}.");
        using FileStream output = File.Create(path);
        resource.CopyTo(output);
    }

    private static void Fetch(HttpClient client, string url, string destination, ByteProgress transfer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage response = client.Send(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        using Stream input = response.Content.ReadAsStream();
        using FileStream output = File.Create(destination);
        transfer.Copy(input, output);
    }
}
