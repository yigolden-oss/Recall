using Microsoft.ML.OnnxRuntime;
using Recall.Core;
using Tokenizers.HuggingFace.Tokenizer;

namespace Recall.Embeddings;

public sealed class E5 : IEncoder, IDisposable
{
    private readonly Manifest manifest;
    private readonly Tokenizer tokenizer;
    private readonly InferenceSession session;
    public Profile Profile { get; }
    // See tests/benchmark/calibrate.py for the labeled calibration set.
    public float MinimumSimilarity => manifest.GraphSha256 == "4aa845c27760e06e9a686b9d8b5d440eae4b6612cd09e5b522b716d3941f77ff" ? 0.780f : 0.795f;

    internal E5(string directory, Manifest manifest)
    {
        this.manifest = manifest;
        Profile = manifest.Profile;
        OrtEnv.Instance().DisableTelemetryEvents();
        using var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Min(Environment.ProcessorCount, 4),
            InterOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        tokenizer = Tokenizer.FromFile(Manifest.FileIn(directory, manifest.Tokenizer));
        try
        {
            // Loading bytes keeps external tensor paths outside the graph resolution process.
            session = new InferenceSession(File.ReadAllBytes(Manifest.FileIn(directory, manifest.Graph)), options);
            if (!session.InputNames.Order().SequenceEqual(manifest.Inputs.Order()) ||
                !session.OutputMetadata.TryGetValue(manifest.Output, out var node) ||
                node.ElementType != typeof(float) || node.Dimensions.Length != (manifest.Pooling == "mean" ? 3 : 2) ||
                node.Dimensions[^1] != manifest.Dimensions)
                throw new InvalidDataException("The ONNX graph does not match its declared inputs, pooling or dimensions.");
        }
        catch
        {
            session?.Dispose();
            tokenizer.Dispose();
            throw;
        }
    }

    public long[] Encode(string text) => tokenizer.Encode(text, true).Single().Ids.Select(x => (long)x).ToArray();
    public int Count(string text) => tokenizer.Encode(text, true).Single().Ids.Count;

    public float[] Query(string text)
    {
        var ids = Encode(manifest.QueryPrefix + text);
        if (ids.Length > manifest.TokenLimit)
            throw new ArgumentException("Query exceeds the 512-token model budget. Shorten it or use keyword search.");
        return Run([ids])[0];
    }

    public float[][] Passages(Passage[] passages) =>
        Run(passages.Select(p => Encode(Chunker.Input(Chunker.BudgetHeading(p.Heading, this), p.Text))).ToArray());

    private float[][] Run(long[][] rows)
    {
        if (rows.Length == 0)
            return [];
        int width = rows.Max(x => x.Length);
        if (width > manifest.TokenLimit)
            throw new InvalidDataException("Passage exceeds the 512-token model budget. Rebuild with model use.");
        int size = checked(rows.Length * width);
        var inputIds = new long[size];
        var attention = new long[size];
        Array.Fill(inputIds, 1L);
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i].CopyTo(inputIds, i * width);
            Array.Fill(attention, 1L, i * width, rows[i].Length);
        }
        long[] shape = [rows.Length, width];
        using var ids = OrtValue.CreateTensorValueFromMemory(inputIds, shape);
        using var mask = OrtValue.CreateTensorValueFromMemory(attention, shape);
        using var types = OrtValue.CreateTensorValueFromMemory(new long[size], shape);
        Dictionary<string, OrtValue> inputs = new() { ["input_ids"] = ids, ["attention_mask"] = mask };
        if (manifest.Inputs.Length == 3)
            inputs["token_type_ids"] = types;
        using var options = new RunOptions();
        using var outputs = session.Run(options, inputs, [manifest.Output]);
        var data = outputs.Single().GetTensorDataAsSpan<float>();
        int stride = manifest.Pooling == "mean" ? width : 1;
        if (data.Length != rows.Length * stride * manifest.Dimensions)
            throw new InvalidDataException("Unexpected model output shape.");
        var result = new float[rows.Length][];
        for (int i = 0; i < rows.Length; i++)
        {
            int count = manifest.Pooling == "mean" ? rows[i].Length : 1;
            var vector = result[i] = new float[manifest.Dimensions];
            // Only sum positions where our right-padding attention mask is one.
            for (int token = 0; token < count; token++)
            {
                var slice = data.Slice((i * stride + token) * vector.Length, vector.Length);
                for (int d = 0; d < vector.Length; d++)
                    vector[d] += slice[d];
            }
            // The positive mean divisor cancels during L2 normalization.
            var norm = MathF.Sqrt(vector.Sum(x => x * x));
            if (!float.IsFinite(norm) || norm == 0)
                throw new InvalidDataException("Model produced an invalid vector.");
            for (int d = 0; d < vector.Length; d++)
                vector[d] /= norm;
        }
        return result;
    }

    public void Dispose()
    {
        session.Dispose();
        tokenizer.Dispose();
    }
}
