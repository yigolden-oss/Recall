using System.Text.Json;

using Microsoft.Win32.SafeHandles;

namespace Recall;

// On Unix even opening Console.Error can send xterm keypad controls to
// stdout, and Console.ReadLine echoes there. Use non-owning handles for
// terminal results and prompts without redirecting the global console.
internal sealed class CommandOutput : IDisposable
{
    private static bool UseHandles => !OperatingSystem.IsWindows() && !Console.IsOutputRedirected;
    private StreamWriter? _out;
    private StreamWriter? _error;

    public TextWriter Out => UseHandles ? _out ??= Open(1) : Console.Out;
    public TextWriter Error => UseHandles ? _error ??= Open(2) : Console.Error;

    private static StreamWriter Open(int descriptor)
        => new(new FileStream(new SafeFileHandle(descriptor, ownsHandle: false), FileAccess.Write)) { AutoFlush = true };

    public string? ReadLine()
    {
        if (!UseHandles)
        {
            return Console.ReadLine();
        }
        using var input = new StreamReader(new FileStream(new SafeFileHandle(0, ownsHandle: false), FileAccess.Read));
        return input.ReadLine();
    }

    public void WriteJson<T>(T value) => Out.WriteLine(JsonSerializer.Serialize(value, typeof(T), Output.Default));

    public void Dispose()
    {
        _out?.Dispose();
        _error?.Dispose();
    }
}
