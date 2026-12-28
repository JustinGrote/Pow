using System.Diagnostics;

public sealed partial class NativeServerTests
{
    [Fact]
    public async Task StaticRequestsCancelWithoutLosingSharedAnalysisAndRejectObsoleteResults()
    {
        if (!OperatingSystem.IsLinux())
            return; // The benchmark's worker reply gate requires Linux and python3.

        var path = Environment.GetEnvironmentVariable("POWERSHELL_LSP_TEST_SERVER");
        Assert.False(string.IsNullOrEmpty(path), "Set POWERSHELL_LSP_TEST_SERVER to the published native executable.");
        var pwsh = Environment.GetEnvironmentVariable("POWERSHELL_LSP_PWSH");
        if (string.IsNullOrEmpty(pwsh))
            pwsh = "pwsh";

        const string script = "scripts/Measure-Initialization.ps1";
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, script)))
            directory = directory.Parent;
        Assert.NotNull(directory);

        var startInfo = new ProcessStartInfo(pwsh)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Path.Combine(directory.FullName, script),
            "-ServerPath", Path.GetFullPath(path!), "-PowerShellPath", pwsh,
            "-ObsoleteWork", "-Iterations", "1", "-EditBurstSize", "4", "-Verbose",
        })
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        Assert.True(process.ExitCode == 0, (await output) + Environment.NewLine + (await errors));
    }
}
