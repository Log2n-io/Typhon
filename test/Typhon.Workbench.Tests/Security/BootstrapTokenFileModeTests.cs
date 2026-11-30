using System;
using System.IO;
using NUnit.Framework;
using Typhon.Workbench.Security;

namespace Typhon.Workbench.Tests.Security;

/// <summary>
/// Review 2: the Workbench's bootstrap token (ADR-048) is readable by the user alone — on POSIX a 0600 file in a 0700 directory from its creation; written
/// with File.WriteAllText it was 0644, so any local account could read it and drive the Workbench. On Windows the per-user profile carries an owner-only
/// ACL, so the mode is asserted only where it exists; the write path runs on both.
/// </summary>
[TestFixture]
public sealed class BootstrapTokenFileModeTests
{
    [Test]
    public void TheTokenFile_IsWrittenForTheUserAlone()
    {
        var dir = Path.Combine(Path.GetTempPath(), "typhon-wb-bootstrap-mode", Guid.NewGuid().ToString("N"));
        try
        {
            var gate = new BootstrapTokenGate(dir);
            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(gate.TokenFilePath), Is.EqualTo(gate.Token));
                Assert.That(File.Exists(gate.TokenFilePath + ".tmp"), Is.False);
            });
            if (OperatingSystem.IsWindows())
            {
                return;
            }
            var fileMode = File.GetUnixFileMode(gate.TokenFilePath);
            var dirMode = File.GetUnixFileMode(dir);
            Assert.That(fileMode, Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite), "0600");
            Assert.That(dirMode, Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "0700");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// On POSIX the per-start token prefers $XDG_RUNTIME_DIR (cleared at logout), falling back to the data directory; the personal access tokens stay in
    /// the persistent data directory either way. The Vite dev proxy reads the same two places in the same order.
    /// </summary>
    [Test]
    [NonParallelizable] // environment variables are process-wide
    public void TheTokenDirectory_PrefersTheXdgRuntimeDirectory_OnPosix()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("POSIX only: Windows has a single token directory.");
        }
        var previous = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "/run/user/4242");
            Assert.That(BootstrapTokenGate.DefaultTokenDirectory(), Is.EqualTo("/run/user/4242/typhon/workbench"));
            Assert.That(PersonalAccessTokenStore.DefaultTokenDirectory(), Is.EqualTo(BootstrapTokenGate.DataTokenDirectory()), "PATs persist");
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
            Assert.That(BootstrapTokenGate.DefaultTokenDirectory(), Is.EqualTo(BootstrapTokenGate.DataTokenDirectory()));
            Assert.That(BootstrapTokenGate.DataTokenDirectory(), Does.EndWith(Path.Combine("Typhon", "Workbench")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", previous);
        }
    }
}
