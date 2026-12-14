using System.Globalization;

using Recall.Core;

namespace Recall.Progress;

// Reports only replace a snapshot. Even a blocked terminal never holds the snapshot lock.
internal sealed class Renderer : IDisposable
{
    private readonly Lock _state = new();
    private readonly Lock _display = new();
    private readonly TimeProvider _clock;
    private readonly Lazy<TextWriter> _output;
    private readonly Func<int> _width;
    private readonly ITimer _timer;
    private readonly long _start;
    private OperationProgress _latest = new("Opening workspace");
    private TimeSpan _excluded;
    private TimeSpan _last;
    private int _length;
    private bool _paused;
    private bool _stopped;

    public Renderer(TimeProvider clock, Func<TextWriter> output, Func<int> width)
    {
        _clock = clock;
        _output = new(output);
        _width = width;
        _start = clock.GetTimestamp();
        _timer = clock.CreateTimer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100));
    }

    public void Report(OperationProgress value)
    {
        lock (_state)
        {
            _latest = value;
        }
    }

    private void Tick()
    {
        // Skip a frame instead of queuing timer threads behind slow output.
        if (!_display.TryEnter())
        {
            return;
        }
        try
        {
            if (_stopped || _paused)
            {
                return;
            }
            TimeSpan elapsed = _clock.GetElapsedTime(_start) - _excluded;
            if (elapsed < TimeSpan.FromSeconds(1) || elapsed - _last < TimeSpan.FromMilliseconds(100))
            {
                return;
            }

            OperationProgress value;
            lock (_state)
            {
                value = _latest;
            }
            _last = elapsed;
            Draw(value, elapsed);
        }
        finally
        {
            _display.Exit();
        }
    }

    private void Draw(OperationProgress? value = null, TimeSpan elapsed = default)
    {
        if (value == null && _length == 0)
        {
            return;
        }
        try
        {
            TextWriter output = _output.Value;
            int available = Math.Clamp(_width() - 1, 0, 512);
            string frame = value is { } current ? Format(current, elapsed, available) : "";
            int length = Math.Min(_length, available);
            if (frame.Length > 0 || length > 0)
            {
                output.Write("\r" + frame.PadRight(length) + (frame.Length == 0 ? "\r" : ""));
                output.Flush();
            }
            _length = frame.Length;
        }
        catch (Exception)
        {
            _stopped = true;
            _length = 0;
        }
    }

    private static string Format(OperationProgress value, TimeSpan elapsed, int available)
    {
        string time = FormattableString.Invariant($"{(long)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}");
        char spinner = "|/-\\"[(int)(elapsed.TotalMilliseconds / 100 % 4)];
        string phase = value.Phase;
        string detail = "";
        if (value.Processed is long done)
        {
            string unit = value.Unit == ProgressUnit.None ? "" : " " + value.Unit.ToString().ToLowerInvariant();
            if ((value.Total ?? done) == 1)
            {
                unit = unit.TrimEnd('s');
            }
            string count = done.ToString(CultureInfo.InvariantCulture);
            if (value.Total is long total && total > 0 && done >= 0 && done <= total)
            {
                int percent = (int)(100m * done / total);
                detail = FormattableString.Invariant($" {percent}% {count}/{total}{unit}");
                int cells = Math.Min(20, available - phase.Length - detail.Length - time.Length - 5);
                if (cells >= 5)
                {
                    string bar = new string('#', percent * cells / 100).PadRight(cells, '-');
                    detail = $" [{bar}]" + detail;
                }
                else if (phase.Length + detail.Length + time.Length + 2 > available)
                {
                    detail = $" {percent}%";
                }
            }
            else
            {
                detail = $" {count}{unit}";
                phase = $"{spinner} {phase}";
            }
        }
        else
        {
            phase = $"{spinner} {phase}";
        }

        if (phase.Length + detail.Length + time.Length + 2 <= available)
        {
            return $"{phase}{detail}  {time}";
        }
        if (available > time.Length + 2)
        {
            return $"{phase[..Math.Min(phase.Length, available - time.Length - 1)]} {time}";
        }
        return available == 0 ? "" : spinner.ToString();
    }

    public void Pause(Action prompt)
    {
        lock (_display)
        {
            _paused = true;
            Draw();
        }
        long start = _clock.GetTimestamp();
        try
        {
            prompt();
        }
        finally
        {
            lock (_display)
            {
                _excluded += _clock.GetElapsedTime(start);
                _paused = false;
            }
        }
    }

    public void Dispose()
    {
        lock (_display)
        {
            _stopped = true;
            Draw();
        }
        _timer.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
