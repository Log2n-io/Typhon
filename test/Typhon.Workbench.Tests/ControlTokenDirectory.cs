using System;
using System.IO;
using NUnit.Framework;
using Typhon.Profiler;

// No namespace on purpose: a [SetUpFixture] outside any namespace applies to the whole assembly.

/// <summary>
/// Points the live-attach control token directory (ADR-078) at a per-run temp directory for the whole suite.
/// </summary>
/// <remarks>
/// Tests that exercise runtime control write a token for their mock's port, exactly as an engine would, and the Workbench reads it back through the same
/// <see cref="LiveControlTokenFile"/>. Set once for the assembly rather than per fixture: the override is process-wide, fixtures run in parallel, and the
/// ports are unique, so one shared directory is both safe and free of races. Without it the suite would write into the developer's real
/// <c>%LOCALAPPDATA%\Typhon\runtime</c>.
/// </remarks>
[SetUpFixture]
public class ControlTokenDirectory
{
    private string _directory;

    [OneTimeSetUp]
    public void Redirect()
    {
        _directory = Path.Combine(Path.GetTempPath(), "typhon-wb-control-tokens", Guid.NewGuid().ToString("N"));
        LiveControlTokenFile.DirectoryOverride = _directory;
    }

    [OneTimeTearDown]
    public void Cleanup()
    {
        LiveControlTokenFile.DirectoryOverride = null;
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // best effort
        }
    }
}
