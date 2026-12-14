using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;
using Recall.Progress;

namespace Recall.Tests;

[TestClass]
public class RendererTests
{
    private sealed class Clock : TimeProvider, ITimer
    {
        private long _now;
        private Action? _tick;
        public bool Disposed { get; private set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _tick = () => callback(state);
            return this;
        }

        public void Advance(int ms)
        {
            _now += ms;
            // Simulate even early and already queued callbacks.
            _tick!();
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    public void TerminalPolicy()
    {
        var terminal = new Terminal(true, true, true, true, false);
        Assert.IsTrue(terminal.Enabled("auto", false));
        Assert.IsFalse(terminal.Enabled("never", false));
        Assert.IsFalse(terminal.Enabled("always", true));
        Assert.IsFalse((terminal with { Interactive = false }).Enabled("auto", false));
        Assert.IsFalse((terminal with { Ci = true }).Enabled("auto", false));
        Assert.IsTrue((terminal with { Ci = true }).Enabled("always", false));
        Assert.IsFalse((terminal with { Input = false }).Enabled("always", false));
        Assert.IsFalse((terminal with { Output = false }).Enabled("always", false));
        Assert.IsFalse((terminal with { Error = false }).Enabled("always", false));
    }

    [TestMethod]
    public void StallsThrottlePromptsAndCleanup()
    {
        var clock = new Clock();
        var output = new StringWriter();
        using var renderer = new Renderer(clock, () => output, () => 100);
        renderer.Report(new("Scanning", 10, null, ProgressUnit.Files));
        clock.Advance(999);
        Assert.AreEqual("", output.ToString());
        clock.Advance(1);
        string first = output.ToString();
        StringAssert.Contains(first, "Scanning 10 files  00:01");
        Assert.IsFalse(first.Contains('%'));
        clock.Advance(99);
        Assert.AreEqual(first, output.ToString());
        clock.Advance(1);
        Assert.AreEqual(2, output.ToString().Count(c => c == '\r'));
        clock.Advance(4000);
        StringAssert.Contains(output.ToString(), "00:05");
        renderer.Pause(() =>
        {
            string before = output.ToString();
            StringAssert.EndsWith(before, "\r");
            clock.Advance(80000);
            Assert.AreEqual(before, output.ToString());
        });
        renderer.Report(new("Indexing", 5, 10, ProgressUnit.Documents));
        clock.Advance(1000);
        string frame = output.ToString().Split('\r')[^1];
        StringAssert.Contains(frame, "[##########----------] 50% 5/10 documents  00:06");
        renderer.Report(new("Finalizing"));
        clock.Advance(100);
        string shorter = output.ToString().Split('\r')[^1];
        Assert.AreEqual(frame.Length, shorter.Length);
        Assert.IsFalse(shorter.Contains("documents"));
        renderer.Dispose();
        Assert.IsTrue(clock.Disposed);
        string cleared = output.ToString();
        StringAssert.EndsWith(cleared, "\r" + new string(' ', shorter.TrimEnd().Length) + "\r");
        clock.Advance(1000);
        Assert.AreEqual(cleared, output.ToString());
    }

    [TestMethod]
    public void LargeCountsZeroTotalsAndResizing()
    {
        var clock = new Clock();
        var output = new StringWriter();
        int width = 110;
        using var renderer = new Renderer(clock, () => output, () => width);
        renderer.Report(new("Processing", 0, 0, ProgressUnit.Documents));
        clock.Advance(1000);
        Assert.IsFalse(output.ToString().Contains('%'));
        renderer.Report(new("Copying", 5_000_000_000, 10_000_000_000, ProgressUnit.Bytes));
        clock.Advance(100);
        StringAssert.Contains(output.ToString(), "50% 5000000000/10000000000 bytes");
        for (width = 80; width >= 1; width--)
        {
            output.GetStringBuilder().Clear();
            clock.Advance(100);
            Assert.IsTrue(output.ToString().TrimStart('\r').Length < width);
            Assert.IsTrue(output.ToString().All(c => c is '\r' or >= ' ' and <= '~'));
        }
    }

    private sealed class SlowWriter(ManualResetEventSlim entered, ManualResetEventSlim resume) : StringWriter
    {
        public override void Write(string? value)
        {
            entered.Set();
            resume.Wait();
            base.Write(value);
        }
    }

    [TestMethod]
    public async Task SlowDisplayDoesNotBlockReports()
    {
        var clock = new Clock();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var writer = new SlowWriter(entered, resume);
        using var renderer = new Renderer(clock, () => writer, () => 80);
        var drawing = Task.Run(() => clock.Advance(1000));
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
            await Task.Run(() => renderer.Report(new("Finalizing"))).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            resume.Set();
            await drawing;
        }
        clock.Advance(100);
        StringAssert.Contains(writer.ToString(), "Finalizing");
    }

    [TestMethod]
    public void BrokenTerminalDisablesRendering()
    {
        var clock = new Clock();
        int reads = 0;
        using var renderer = new Renderer(clock, () => new StringWriter(), () =>
        {
            reads++;
            throw new IOException();
        });
        clock.Advance(2000);
        clock.Advance(1000);
        Assert.AreEqual(1, reads);
    }
}
