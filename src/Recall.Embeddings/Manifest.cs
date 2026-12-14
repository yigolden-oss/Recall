using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Recall.Core;

namespace Recall.Embeddings;

public sealed record ModelKey(string Id, string Revision)
{
    [JsonIgnore]
    public string Key => $"{Id}@{Revision}";

    public static ModelKey Parse(string key)
    {
        string[] parts = key.Split('@');
        if (parts.Length != 2 || !Safe(parts[0]) || !Safe(parts[1]))
        {
            throw new ArgumentException("Expected a model key of the form <id>@<revision>.");
        }

        return new(parts[0], parts[1]);
    }

    internal static bool Safe(string name) => !string.IsNullOrEmpty(name) && name.Length <= 128 && char.IsAsciiLetterOrDigit(name[0])
        && name[^1] != '.' && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

public sealed record Manifest(string Id, string Revision, string Adapter, string Graph, string GraphSha256, string Tokenizer,
    string TokenizerSha256, string[] Inputs, string Output, int TokenLimit, int Dimensions, string QueryPrefix,
    string PassagePrefix, string Pooling, string Normalization)
{
    internal const string Qwen = "qwen3-embedding-0.6b";
    internal const string QwenGraph = "6d0ea863f78b4a84afa3c7fcba1ec341572b5e28121aef77b7092b1dfdf679c7";
    private const string QwenTokenizer = "def76fb086971c7867b829c23a26261e38d9d74e02139253b38aeb9df8b4b50a";
    private const string Instruction = "Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery:";
    private static readonly string[] QwenInputs = ["input_ids", "attention_mask", "position_ids",
        .. Enumerable.Range(0, 28).SelectMany(i => new[] { $"past_key_values.{i}.key", $"past_key_values.{i}.value" })];

    private const string TokenizerDigest = "0b44a9d7b51c3c62626640cda0e2c2f70fdacdc25bbbd68038369d14ebdf4c39";
    private string AdapterVersion => Adapter == Qwen ? "qwen3-cpu-v1" : "e5-cpu-v1";

    [JsonIgnore]
    public string Key => $"{Id}@{Revision}";

    [JsonIgnore]
    public Profile Profile
    {
        get
        {
            Manifest canonical = this with { Id = "", Revision = "", Graph = "", Tokenizer = "" };
            string settings = AdapterVersion + "\n" + JsonSerializer.Serialize(canonical, ModelJson.Default.Manifest);
            return new(Key, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(settings))));
        }
    }

    public static Manifest Read(string folder)
    {
        CheckPath(folder);
        string file = FileIn(folder, "manifest.json");
        if (new FileInfo(file).Length > 65536)
        {
            throw new InvalidDataException("Oversized model manifest.");
        }

        Manifest m = JsonSerializer.Deserialize(File.ReadAllBytes(file), ModelJson.Default.Manifest)
            ?? throw new InvalidDataException("Expected a package manifest.");
        ModelKey.Parse(m.Key);
        if (!ModelKey.Safe(m.Graph) || !ModelKey.Safe(m.Tokenizer) || m.Graph == m.Tokenizer ||
            !m.Graph.EndsWith(".onnx", StringComparison.Ordinal) || !m.Tokenizer.EndsWith(".json", StringComparison.Ordinal) ||
            m.Tokenizer == "manifest.json")
        {
            throw new InvalidDataException("Graph and tokenizer must be distinct local .onnx and .json filenames.");
        }

        if (m.Adapter == Qwen)
        {
            if (m.Dimensions != 1024 || m.TokenLimit != 512 || m.QueryPrefix != Instruction || m.PassagePrefix != "" ||
                m.Normalization != "l2" || m.Pooling != "last_token" || m.Output != "last_hidden_state" ||
                !m.Inputs.SequenceEqual(QwenInputs) || m.TokenizerSha256 != QwenTokenizer || m.GraphSha256 != QwenGraph)
            {
                throw new InvalidDataException("Incompatible Qwen3 manifest, tokenizer or graph digest.");
            }
            return m;
        }

        if (m.Adapter != "multilingual-e5-small" || m.Dimensions != 384 || m.TokenLimit != 512 ||
            m.QueryPrefix != "query: " || m.PassagePrefix != "passage: " || m.Normalization != "l2" ||
            m.Pooling is not ("mean" or "pooled") || !ModelKey.Safe(m.Output) ||
            m.Inputs is not (["input_ids", "attention_mask", "token_type_ids"] or ["input_ids", "attention_mask"]) ||
            m.TokenizerSha256 != TokenizerDigest || m.GraphSha256 is not { Length: 64 } || !m.GraphSha256.All(char.IsAsciiHexDigitLower))
        {
            throw new InvalidDataException("Incompatible E5 manifest, tokenizer or graph digest.");
        }

        return m;
    }

    public static void CheckPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException($"Linked package paths are not allowed: {path}");
        }
    }

    public static string FileIn(string folder, string name)
    {
        if (!ModelKey.Safe(name))
        {
            throw new InvalidDataException("Invalid package file name.");
        }

        string path = Path.Combine(folder, name);
        CheckPath(path);
        return path;
    }

    internal void Verify(string folder, Func<string, string> digest)
    {
        if (digest(FileIn(folder, Graph)) != GraphSha256 || digest(FileIn(folder, Tokenizer)) != TokenizerSha256)
        {
            throw new InvalidDataException($"SHA-256 mismatch in {Key}.");
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(Manifest))]
[JsonSerializable(typeof(ModelKey))]
internal partial class ModelJson : JsonSerializerContext;
