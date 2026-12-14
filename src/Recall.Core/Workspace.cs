namespace Recall.Core;

public sealed record Workspace(string Home)
{
    public string Database => Path.Combine(Home, "recall.db");
    public string Indexes => Path.Combine(Home, "indexes");
    public string Models => Path.Combine(Home, "models");
    public string Staging => Path.Combine(Home, "staging");
    public static string BundledModels => Path.Combine(AppContext.BaseDirectory, "models");

    public static Workspace Resolve(string? value)
    {
        if (value is null)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrEmpty(local))
            {
                throw new InvalidOperationException("Local application data unavailable. Set RECALL_HOME to an absolute directory.");
            }

            value = Path.Combine(local, "Recall");
        }

        if (!Path.IsPathFullyQualified(value))
        {
            throw new ArgumentException("RECALL_HOME must be an absolute path.");
        }

        return new Workspace(Path.GetFullPath(value));
    }

    public IDisposable LockWriter(int timeout = 30000)
    {
        Directory.CreateDirectory(Home);
        return OpenLock(Path.Combine(Home, "writer.lock"), true, timeout: timeout);
    }

    public static FileStream OpenLock(string path, bool exclusive, bool create = true, int timeout = 30000)
    {
        long start = Environment.TickCount64;
        while (true)
        {
            try
            {
                return new FileStream(path, create ? FileMode.OpenOrCreate : FileMode.Open,
                    exclusive ? FileAccess.ReadWrite : FileAccess.Read, exclusive ? FileShare.None : FileShare.Read);
            }
            catch (IOException e) when (e is not FileNotFoundException and not DirectoryNotFoundException && Environment.TickCount64 - start < timeout)
            {
                Thread.Sleep(50);
            }
        }
    }
}
