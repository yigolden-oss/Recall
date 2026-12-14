using Microsoft.ML.OnnxRuntime;

using Recall.Core;

using Tokenizers.HuggingFace.Tokenizer;

namespace Recall.Embeddings;

public sealed class E5 : IEncoder, IDisposable
{
    private const string Int8 = "4d24e2bc01a447951524466ef533e52944bf48509e6552810bcee1a2711cb02c";
    private const string Fp32 = "4aa845c27760e06e9a686b9d8b5d440eae4b6612cd09e5b522b716d3941f77ff";

    private readonly Manifest _manifest;
    private readonly Tokenizer _tokenizer;
    private readonly InferenceSession _session;
    public Profile Profile { get; }
    // See tests/benchmark/calibrate.py for the labeled calibration set.
    public float MinimumSimilarity => _manifest.GraphSha256 == Fp32 ? 0.795f : 0.800f;

    static E5()
    {
        // Device discovery runs before session logging settings take effect.
        var options = new EnvironmentCreationOptions
        {
            logLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        OrtEnv.CreateInstanceWithOptions(ref options).DisableTelemetryEvents();
    }

    internal E5(string directory, Manifest manifest)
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
            // The two verified catalog exports are self-contained. Let ORT read them
            // directly to avoid retaining a second copy of the weights on the managed heap.
            // For other graphs omit the base path so they cannot resolve external tensors.
            string path = Manifest.FileIn(directory, _manifest.Graph);
            _session = _manifest.GraphSha256 is Int8 or Fp32
                ? new InferenceSession(path, options)
                : new InferenceSession(File.ReadAllBytes(path), options);
            if (!_session.InputNames.Order().SequenceEqual(_manifest.Inputs.Order()) ||
                !_session.OutputMetadata.TryGetValue(_manifest.Output, out NodeMetadata? node) ||
                node.ElementType != typeof(float) || node.Dimensions.Length != (_manifest.Pooling == "mean" ? 3 : 2) ||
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
        => Run([.. passages.Select(p => Encode(Chunker.Input(Chunker.BudgetHeading(p.Heading, this), p.Text)))]);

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
        if (_manifest.Inputs.Length == 3)
        {
            inputs["token_type_ids"] = types;
        }

        using var options = new RunOptions();
        using IDisposableReadOnlyCollection<OrtValue> outputs = _session.Run(options, inputs, [_manifest.Output]);
        ReadOnlySpan<float> data = outputs.Single().GetTensorDataAsSpan<float>();
        int stride = _manifest.Pooling == "mean" ? width : 1;
        if (data.Length != rows.Length * stride * _manifest.Dimensions)
        {
            throw new InvalidDataException("Unexpected model output shape.");
        }

        float[][] result = new float[rows.Length][];
        for (int i = 0; i < rows.Length; i++)
        {
            int count = _manifest.Pooling == "mean" ? rows[i].Length : 1;
            float[] vector = result[i] = new float[_manifest.Dimensions];
            // Only sum positions where our right-padding attention mask is one.
            for (int token = 0; token < count; token++)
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
