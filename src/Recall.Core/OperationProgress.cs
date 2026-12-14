namespace Recall.Core;

public enum ProgressUnit { None, Files, Documents, Chunks, Bytes }

// Counts refer only to the current phase. An unknown total stays null until
// enumeration finishes. A complete phase does not imply a complete operation.
public readonly record struct OperationProgress(string Phase, long? Processed = null, long? Total = null,
    ProgressUnit Unit = ProgressUnit.None);

// One counter spans all files in a transfer. Never claim a percentage once
// the source has grown past the original estimate.
public sealed class ByteProgress
{
    private readonly Action<OperationProgress>? _report;
    private readonly string _phase;
    private readonly long _total;
    private long _written;

    public ByteProgress(string phase, long total, Action<OperationProgress>? report)
    {
        _phase = phase;
        _total = total;
        _report = report;
        Advance(0);
    }

    public void Advance(int count)
    {
        _written += count;
        _report?.Invoke(new(_phase, _written, _written <= _total ? _total : null, ProgressUnit.Bytes));
    }

    public void Copy(Stream input, Stream output)
    {
        byte[] buffer = new byte[65536];
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            output.Write(buffer, 0, count);
            Advance(count);
        }
    }
}
