using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace RoslynCodeLens.Tests.Fixtures;

/// <summary>
/// Restores a fixture solution once, even when several test hosts start on a cold checkout.
///
/// A multi-targeted test project runs one test host per target framework, and the hosts share the
/// fixture folders on disk. Two hosts running <c>dotnet restore</c> on the same fixture race on its
/// <c>project.assets.json</c> and one of them fails. The hosts are separate processes, so the
/// restore is serialized with a lock file, and the assets are checked again once the lock is held.
/// </summary>
internal static class FixtureRestore
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan s_drainTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The variables <c>MSBuildLocator.RegisterDefaults</c> sets in this process, pinned to the SDK that
    /// matches the test host's runtime. A child <c>dotnet restore</c> resolves its own SDK, which can be a
    /// different one when several are installed and no global.json pins it. With
    /// <c>MSBUILD_EXE_PATH</c> inherited, that restore starts its worker nodes from the other SDK's
    /// MSBuild.dll, the node handshake fails, and the restore exits 1 with no output while the orphaned
    /// nodes wait out their connection timeout holding the redirected output pipes open (#571).
    /// </summary>
    internal static readonly string[] LocatorVariables = ["MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath"];

    public static async Task EnsureAsync(string solutionPath, string label, Func<bool> isRestored)
    {
        // Checked only under the lock: a multi-project fixture can show one project's assets while
        // another host is still restoring the rest.
        await using var gate = await AcquireAsync(solutionPath).ConfigureAwait(false);

        // Another host may have restored while this one waited for the lock.
        if (isRestored())
            return;

        var psi = CreateStartInfo(solutionPath);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start 'dotnet restore' for the {label}.");

        // Reading StandardOutput and StandardError directly puts them in synchronous mode, and
        // disposing the Process does not close streams in that mode. Release them here, so a
        // descendant holding a pipe open does not keep the readers alive after this method ends.
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(s_timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Kill it before the lock is released, or the next host restores next to a live restore.
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }

                // Kill returns before the process is gone, so wait for it before the lock is released.
                using var reaped = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await process.WaitForExitAsync(reaped.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }

                throw new TimeoutException($"'dotnet restore' for the {label} did not finish within {s_timeout}.");
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"'dotnet restore' for the {label} failed (exit {process.ExitCode}):\n" +
                    $"{await ReadWithinAsync(stdout, s_drainTimeout).ConfigureAwait(false)}\n" +
                    $"{await ReadWithinAsync(stderr, s_drainTimeout).ConfigureAwait(false)}");
            }
        }
        finally
        {
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string solutionPath)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("restore");
        psi.ArgumentList.Add(solutionPath);
        // No node or build server may outlive the restore: it would inherit the output pipes.
        psi.ArgumentList.Add("--disable-build-servers");

        foreach (var name in LocatorVariables)
            psi.Environment.Remove(name);

        return psi;
    }

    /// <summary>
    /// Reads the rest of a redirected stream, but gives up once <paramref name="timeout"/> passes. The read
    /// ends only when every process holding the pipe's write end has closed it, and a descendant of the
    /// restore can outlive it; the restore's exit code is reported either way.
    /// </summary>
    internal static async Task<string> ReadWithinAsync(Task<string> read, TimeSpan timeout)
    {
        try
        {
            return await read.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return $"<output unavailable: the pipe was still held open {timeout.TotalSeconds:0.#} s after the restore exited>";
        }
    }

    internal static string LockPath(string solutionPath)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(solutionPath)))[..16];
        return Path.Combine(Path.GetTempPath(), $"roslyn-codelens-fixture-restore-{key}.lock");
    }

    private static async Task<FileStream> AcquireAsync(string solutionPath)
    {
        var lockPath = LockPath(solutionPath);
        var deadline = DateTime.UtcNow + s_timeout;

        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            }
        }
    }
}
