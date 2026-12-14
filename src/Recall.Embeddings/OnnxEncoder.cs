using Microsoft.ML.OnnxRuntime;

using Recall.Core;

using Tokenizers.HuggingFace.Tokenizer;

namespace Recall.Embeddings;

public sealed class OnnxEncoder : IEncoder, IDisposable
{
    private const string Int8 = "4d24e2bc01a447951524466ef533e52944bf48509e6552810bcee1a2711cb02c";
    private const string Fp32 = "4aa845c27760e06e9a686b9d8b5d440eae4b6612cd09e5b522b716d3941f77ff";

    private readonly Manifest _manifest;
    private readonly Tokenizer _tokenizer;
    private readonly InferenceSession _session;
    public Profile Profile { get; }
    public int Dimensions => _manifest.Dimensions;
    public string PassagePrefix => _manifest.PassagePrefix;
    private bool IsQwen => _manifest.Adapter == Manifest.Qwen;

    // See tests/benchmark/calibrate.py for the labeled calibration set.
    public float MinimumSimilarity => _manifest.GraphSha256 switch
    {
        Manifest.QwenGraph => 0.38f,
        Fp32 => 0.795f,
        _ => 0.800f
    };

    static OnnxEncoder()
    {
        // Device discovery runs before session logging settings take effect.
        var options = new EnvironmentCreationOptions
        {
            logLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        OrtEnv.CreateInstanceWithOptions(ref options).DisableTelemetryEvents();
    }

    internal OnnxEncoder(string directory, Manifest manifest)
    {
        _manifest = manifest;
        Profile = _manifest.Profile;
        using var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Min(Environment.ProcessorCount, 4),
            InterOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        _tokenizer = Tokenizer.FromFile(Manifest.FileIn(directory, _manifest.Tokenizer));
        try
        {
            // The verified catalog exports are self-contained. Let ORT read them
            // directly to avoid retaining a second copy of the weights on the managed heap.
            // For other graphs omit the base path so they cannot resolve external tensors.
            string path = Manifest.FileIn(directory, _manifest.Graph);
            _session = _manifest.GraphSha256 is Int8 or Fp32 or Manifest.QwenGraph
                ? new InferenceSession(path, options)
                : new InferenceSession(File.ReadAllBytes(path), options);
            if (!_session.InputNames.Order().SequenceEqual(_manifest.Inputs.Order()) ||
                !_session.OutputMetadata.TryGetValue(_manifest.Output, out NodeMetadata? node) ||
                node.ElementType != typeof(float) || node.Dimensions.Length != (_manifest.Pooling == "pooled" ? 2 : 3) ||
                node.Dimensions[^1] != _manifest.Dimensions)
            {
                throw new InvalidDataException("The ONNX graph does not match its declared inputs, pooling or dimensions.");
            }
        }
        catch
        {
            _session?.Dispose();
            _tokenizer.Dispose();
            throw;
        }
    }

    public long[] Encode(string text) => [.. _tokenizer.Encode(text, true).Single().Ids.Select(x => (long)x)];
    public int Count(string text) => _tokenizer.Encode(text, true).Single().Ids.Count;

    public float[] Query(string text)
    {
        long[] ids = Encode(_manifest.QueryPrefix + text);
        if (ids.Length > _manifest.TokenLimit)
        {
            throw new ArgumentException("Query exceeds the 512-token model budget. Shorten it or use keyword search.");
        }

        return Run([ids])[0];
    }

    public float[][] Passages(Passage[] passages)
    {
        long[] Tokens(Passage p) => Encode(Chunker.Input(Chunker.BudgetHeading(p.Heading, this), p.Text, this));
        // Dynamic INT8 scales in Qwen depend on the other rows in a batch.
        // Keep a passage's vector stable across incremental and full rebuilds.
        return IsQwen ? [.. passages.Select(p => Run([Tokens(p)])[0])] : Run([.. passages.Select(Tokens)]);
    }

    private float[][] Run(long[][] rows)
    {
        if (rows.Length == 0)
        {
            return [];
        }

        int width = rows.Max(x => x.Length);
        if (width > _manifest.TokenLimit)
        {
            throw new InvalidDataException("Passage exceeds the 512-token model budget. Rebuild with model use.");
        }

        int size = checked(rows.Length * width);
        long[] inputIds = new long[size];
        long[] attention = new long[size];
        Array.Fill(inputIds, IsQwen ? 151643L : 1L);
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i].CopyTo(inputIds, i * width);
            Array.Fill(attention, 1L, i * width, rows[i].Length);
        }
        long[] shape = [rows.Length, width];
        using var ids = OrtValue.CreateTensorValueFromMemory(inputIds, shape);
        using var mask = OrtValue.CreateTensorValueFromMemory(attention, shape);
        long[] auxiliary = new long[size];
        if (IsQwen)
        {
            for (int i = 0; i < size; i++)
            {
                auxiliary[i] = i % width;
            }
        }
        using var positionsOrTypes = OrtValue.CreateTensorValueFromMemory(auxiliary, shape);
        // Each passage starts a fresh sequence. All layers share the same empty KV cache.
        using var emptyCache = IsQwen
            ? OrtValue.CreateTensorValueFromMemory(Array.Empty<float>(), [rows.Length, 8, 0, 128])
            : null;
        Dictionary<string, OrtValue> inputs = new() { ["input_ids"] = ids, ["attention_mask"] = mask };
        if (emptyCache != null)
        {
            inputs["position_ids"] = positionsOrTypes;
            foreach (string name in _manifest.Inputs.Skip(3))
            {
                inputs[name] = emptyCache;
            }
        }
        else if (_manifest.Inputs.Length == 3)
        {
            inputs["token_type_ids"] = positionsOrTypes;
        }

        using var options = new RunOptions();
        using IDisposableReadOnlyCollection<OrtValue> outputs = _session.Run(options, inputs, [_manifest.Output]);
        ReadOnlySpan<float> data = outputs.Single().GetTensorDataAsSpan<float>();
        int stride = _manifest.Pooling == "pooled" ? 1 : width;
        if (data.Length != rows.Length * stride * _manifest.Dimensions)
        {
            throw new InvalidDataException("Unexpected model output shape.");
        }

        float[][] result = new float[rows.Length][];
        for (int i = 0; i < rows.Length; i++)
        {
            int count = _manifest.Pooling == "pooled" ? 1 : rows[i].Length;
            float[] vector = result[i] = new float[_manifest.Dimensions];
            // Only sum positions where our right-padding attention mask is one.
            for (int token = IsQwen ? count - 1 : 0; token < count; token++)
            {
                ReadOnlySpan<float> slice = data.Slice((i * stride + token) * vector.Length, vector.Length);
                for (int d = 0; d < vector.Length; d++)
                {
                    vector[d] += slice[d];
                }
            }
            // The positive mean divisor cancels during L2 normalization.
            float norm = MathF.Sqrt(vector.Sum(x => x * x));
            if (!float.IsFinite(norm) || norm == 0)
            {
                throw new InvalidDataException("Model produced an invalid vector.");
            }

            for (int d = 0; d < vector.Length; d++)
            {
                vector[d] /= norm;
            }
        }
        return result;
    }

    public void Dispose()
    {
        _session.Dispose();
        _tokenizer.Dispose();
    }
}
