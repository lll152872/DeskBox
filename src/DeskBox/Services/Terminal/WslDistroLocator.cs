using System.Diagnostics;
using System.Text;

namespace DeskBox.Services.Terminal;

/// <summary>
/// Resolves which WSL distribution the terminal should attach to.
///
/// Kept in the service layer because UI layers are barred from launching processes directly
/// (see FileOpenEcosystemHardeningTests); a shell probe is a service concern anyway.
/// </summary>
internal static class WslDistroLocator
{
    /// <summary>
    /// Returns the first distribution reported by <c>wsl.exe -l -q</c>, which is the user's
    /// default one, or null when WSL is not installed or has no distributions.
    /// </summary>
    internal static string? ResolveDefaultDistro(int timeoutMs = 4000)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "wsl.exe",
                Arguments = "-l -q",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                // wsl.exe writes its console output as UTF-16LE, not UTF-8. Reading it as
                // UTF-8 yields interleaved NUL bytes and a garbage distro name.
                StandardOutputEncoding = Encoding.Unicode
            };

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(timeoutMs);

            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim().Trim('\0', '\r', ' ');
                if (line.Length > 0)
                {
                    return line;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Terminal] wsl.exe probe failed: {ex.Message}");
        }

        return null;
    }
}
