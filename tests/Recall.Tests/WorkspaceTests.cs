using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;

namespace Recall.Tests;

[TestClass]
public class WorkspaceTests
{
    [TestMethod]
    public void RequiresAbsoluteOverride()
    {
        Assert.Throws<ArgumentException>(() => Workspace.Resolve("relative"));
        DirectoryInfo path = Directory.CreateTempSubdirectory();
        try
        {
            var home = Workspace.Resolve(path.FullName);
            using (home.LockWriter())
            {
                Assert.IsTrue(File.Exists(Path.Combine(path.FullName, "writer.lock")));
            }

            Assert.AreEqual(Path.Combine(path.FullName, "recall.db"), home.Database);
        }
        finally
        {
            path.Delete(true);
        }
    }
}
