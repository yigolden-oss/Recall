using Recall.Core;

namespace Recall.Embeddings;

public sealed partial class Models
{
    public Package Install(string source)
    {
        string folder = Path.GetFullPath(source);
        var manifest = Manifest.Read(folder);
        return Stage(stage =>
        {
            foreach (string file in new[] { "manifest.json", manifest.Graph, manifest.Tokenizer, "LICENSE" })
            {
                File.Copy(Manifest.FileIn(folder, file), Path.Combine(stage, file));
            }
        });
    }

    private static void EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        Manifest.CheckPath(path);
    }

    public Package Stage(Action<string> populate)
    {
        EnsureDirectory(home.Staging);
        string stage = Path.Combine(home.Staging, Id.New("install"));
        EnsureDirectory(stage);
        try
        {
            populate(stage);
            var manifest = Manifest.Read(stage);
            manifest.Verify(stage, Digest);
            if (new FileInfo(Manifest.FileIn(stage, "LICENSE")).Length == 0)
            {
                throw new InvalidDataException("A nonempty model LICENSE is required.");
            }

            foreach (Package other in Discover(manifest.Key))
            {
                if (other.Error != null || other.Profile != manifest.Profile)
                {
                    throw new InvalidOperationException("Conflicting revision. Choose a distinct revision or remove the invalid user copy.");
                }

                if (other.Source == "user")
                {
                    return other;
                }
            }
            using (var check = new OnnxEncoder(stage, manifest))
            {
                check.Query("Recall installation check");
                check.Passages([new Passage(0, 4, null, null, 1, 1, "test")]);
            }
            EnsureDirectory(home.Models);
            string model = Path.Combine(home.Models, manifest.Id);
            EnsureDirectory(model);
            string destination = Path.Combine(model, manifest.Revision);
            Directory.Move(stage, destination);
            return new Package(manifest.Key, "user", destination, manifest, null);
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                Directory.Delete(stage, true);
            }
        }
    }

    public void Remove(string key, Profile? active)
    {
        ModelKey.Parse(key);
        Package package = Discover(key).SingleOrDefault(x => x.Source == "user") ??
            throw new ArgumentException("No user copy found. Bundled models are read-only.");
        if (active?.Key == key && (package.Manifest == null || active == package.Profile))
        {
            throw new InvalidOperationException("Cannot remove the active model. Use a different revision first.");
        }

        Manifest.CheckPath(package.Directory);
        EnsureDirectory(home.Staging);
        string removed = Path.Combine(home.Staging, Id.New("removed"));
        Directory.Move(package.Directory, removed);
        Directory.Delete(removed, true);
    }
}
