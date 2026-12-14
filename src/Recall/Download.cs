using Recall.Embeddings;

namespace Recall;

// This is the only command that may initiate network access.
internal static class Download
{
    private const string BaseUrl = "https://huggingface.co/Xenova/multilingual-e5-small/resolve/761b726dd34fb83930e26aab4e9ac3899aa1fa78/";

    public static Package Install(Models models, string key)
    {
        string graph = key switch
        {
            "multilingual-e5-small@int8-v1" => "onnx/model_int8.onnx",
            "multilingual-e5-small@fp32-v1" => "onnx/model.onnx",
            _ => throw new ArgumentException("Catalog revisions: multilingual-e5-small@int8-v1, multilingual-e5-small@fp32-v1.")
        };
        string revision = ModelKey.Parse(key).Revision;
        return models.Stage(stage =>
        {
            CopyResource(revision + ".json", Path.Combine(stage, "manifest.json"));
            CopyResource("LICENSE", Path.Combine(stage, "LICENSE"));
            var manifest = Manifest.Read(stage);
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            Fetch(client, graph, Path.Combine(stage, manifest.Graph));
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
