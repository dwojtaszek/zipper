using Xunit;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public abstract class WorkingDirectoryTestBase : TempDirectoryTestBase
{
    private readonly string originalCurrentDirectory = Directory.GetCurrentDirectory();

    protected WorkingDirectoryTestBase()
    {
        // Keep path-validation tests inside their owned temp directory, not the repository.
        // Serialized via [Collection("ConsoleTests")] so Directory.SetCurrentDirectory never
        // races with other CWD-sensitive tests while unrelated test collections run in parallel.
        Directory.SetCurrentDirectory(this.TempDir);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Directory.SetCurrentDirectory(this.originalCurrentDirectory);
        }

        base.Dispose(disposing);
    }
}
