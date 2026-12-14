using Recall.Core;

namespace Recall.Progress;

internal readonly record struct Terminal(bool Input, bool Output, bool Error, bool Interactive, bool Ci)
{
    public bool Enabled(string mode, bool json) => !json && Input && Output && Error &&
        (mode == "always" || mode == "auto" && Interactive && !Ci);

    public static Terminal Detect() => new(!Console.IsInputRedirected, !Console.IsOutputRedirected,
        !Console.IsErrorRedirected, Environment.UserInteractive && Environment.GetEnvironmentVariable("TERM") != "dumb",
        new[] { "CI", "CONTINUOUS_INTEGRATION", "GITHUB_ACTIONS", "TF_BUILD", "GITLAB_CI", "JENKINS_URL",
            "TEAMCITY_VERSION", "BUILDKITE", "CIRCLECI", "TRAVIS" }.Any(key => Environment.GetEnvironmentVariable(key) != null));
}

internal sealed class CommandProgress : IDisposable
{
    private readonly Renderer? _renderer;
    private bool _listening;
    public Action<OperationProgress>? Report { get; }

    public CommandProgress(string mode, bool json)
    {
        if (json || mode == "never")
        {
            return;
        }
        try
        {
            if (Terminal.Detect().Enabled(mode, json))
            {
                // Initializing the console can itself emit terminal controls.
                // Leave it untouched when no frame is ever drawn.
                _renderer = new Renderer(TimeProvider.System, Open, () => Console.WindowWidth);
                Report = _renderer.Report;
            }
        }
        catch (Exception)
        {
            // Console capabilities are optional, even with --progress always.
            _renderer?.Dispose();
        }
    }

    private TextWriter Open()
    {
        Console.CancelKeyPress += Interrupt;
        _listening = true;
        return Console.Out;
    }

    private void Interrupt(object? sender, ConsoleCancelEventArgs e) => _renderer?.Dispose();

    public void Confirm(Action prompt)
    {
        if (_renderer == null)
        {
            prompt();
        }
        else
        {
            _renderer.Pause(prompt);
        }
    }

    public void Dispose()
    {
        _renderer?.Dispose();
        if (_listening)
        {
            Console.CancelKeyPress -= Interrupt;
        }
    }
}
