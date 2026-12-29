using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Fact]
    public async Task SpecterRulesReportFindingsAndSkipDeferredParses()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = "gci\n", languageId = "powershell" } });
        var finding = Assert.Single(await SpecterDiagnosticsAsync(server, Uri));
        Assert.Equal("AvoidUsingCmdletAliases", finding.GetProperty("code").GetString());
        Assert.Equal(JsonSerializer.Serialize(Range(0, 0, 0, 3)), finding.GetProperty("range").GetRawText());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = "using module ./missing.psm1\ngci\n" } },
        });
        Assert.Empty(await SpecterDiagnosticsAsync(server, Uri));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task RunspaceRulesRunInTheWorkerOnlyWhenEnabled()
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"runspace-rules-{Guid.NewGuid():N}"));
        try
        {
            string rules = Path.Combine(root.FullName, "GetDateRule.psm1");
            await File.WriteAllTextAsync(rules, """
                function Measure-NoGetDate {
                    param([System.Management.Automation.Language.ScriptBlockAst] $ScriptBlockAst)
                    foreach ($command in $ScriptBlockAst.FindAll({ param($ast) $ast -is [System.Management.Automation.Language.CommandAst] }, $true)) {
                        if ($command.GetCommandName() -eq 'Get-Date') {
                            [pscustomobject]@{ Message = 'Avoid Get-Date.'; Extent = $command.Extent; Severity = 'Warning' }
                        }
                    }
                }
                Export-ModuleMember -Function Measure-NoGetDate
                """);

            await using var server = new NativeServer();
            await server.InitializeAsync();
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = Uri, version = 1, text = "Get-Date\n", languageId = "powershell" } });
            Assert.Empty(await SpecterDiagnosticsAsync(server, Uri));

            await server.SendAsync("powershell/setRunspaceRules", null, new { enabled = true, rulePaths = new[] { rules } });
            var finding = Assert.Single(await SpecterDiagnosticsAsync(server, Uri));
            Assert.Equal("NoGetDate", finding.GetProperty("code").GetString());
            Assert.Equal("Avoid Get-Date.", finding.GetProperty("message").GetString());

            await server.SendAsync("powershell/setRunspaceRules", null, new { enabled = false, rulePaths = new[] { rules } });
            Assert.Empty(await SpecterDiagnosticsAsync(server, Uri));

            // Re-enabling starts a fresh worker, so an edited rule module is reloaded.
            await File.WriteAllTextAsync(rules, (await File.ReadAllTextAsync(rules)).Replace("Avoid Get-Date.", "Edited rule."));
            await server.SendAsync("powershell/setRunspaceRules", null, new { enabled = true, rulePaths = new[] { rules } });
            Assert.Equal("Edited rule.", Assert.Single(await SpecterDiagnosticsAsync(server, Uri)).GetProperty("message").GetString());
            await server.ShutdownAsync();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PendingDiagnosticsRetriggerWhenRunspaceRuleSettingsChange()
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"runspace-retrigger-{Guid.NewGuid():N}"));
        try
        {
            string rules = Path.Combine(root.FullName, "SlowRule.psm1");
            await File.WriteAllTextAsync(rules, """
                function Measure-Slow {
                    param([System.Management.Automation.Language.ScriptBlockAst] $ScriptBlockAst)
                    Start-Sleep -Seconds 30
                }
                Export-ModuleMember -Function Measure-Slow
                """);

            await using var server = new NativeServer();
            await server.InitializeAsync();
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = Uri, version = 1, text = "gci\n", languageId = "powershell" } });
            await server.SendAsync("powershell/setRunspaceRules", null, new { enabled = true, rulePaths = new[] { rules } });
            await server.SendAsync("textDocument/diagnostic", 100, new { textDocument = new { uri = Uri } });
            await Task.Delay(TimeSpan.FromSeconds(1));
            await server.SendAsync("powershell/setRunspaceRules", null, new { enabled = false, rulePaths = Array.Empty<string>() });

            var error = (await ReadResponseAsync(server, 100).WaitAsync(TimeSpan.FromSeconds(20))).GetProperty("error");
            Assert.Equal(-32802, error.GetProperty("code").GetInt32());
            Assert.True(error.GetProperty("data").GetProperty("retriggerRequest").GetBoolean());
            Assert.Equal("AvoidUsingCmdletAliases",
                Assert.Single(await SpecterDiagnosticsAsync(server, Uri)).GetProperty("code").GetString());
            await server.ShutdownAsync();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SpecterRulesDoNotReadFilesNamedByManifests()
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"manifest-rules-{Guid.NewGuid():N}"));
        try
        {
            string path = Path.Combine(root.FullName, "Sample.psd1");
            string text = $"@{{ ModuleVersion = '1.0'; RootModule = '{(OperatingSystem.IsWindows() ? @"\\.\CON" : "/dev/stdin")}'; FunctionsToExport = '*' }}\n";
            await File.WriteAllTextAsync(path, text);
            string uri = new Uri(path).AbsoluteUri;
            await using var server = new NativeServer();
            await server.InitializeAsync();
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text, languageId = "powershell" } });

            Assert.DoesNotContain(await SpecterDiagnosticsAsync(server, uri).WaitAsync(TimeSpan.FromSeconds(30)),
                finding => finding.GetProperty("code").GetString() == "UseToExportFieldsInManifest");
            await server.ShutdownAsync();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SpecterRulesDoNotReadDscSchemaFiles()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"dsc-rules-{Guid.NewGuid():N}"));
        try
        {
            string path = Path.Combine(root.FullName, "Sample.psm1");
            // A FIFO blocks any reader until a writer opens it.
            using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", Path.Combine(root.FullName, "Sample.schema.mof")))
                await mkfifo.WaitForExitAsync();
            string text = """
                function Get-TargetResource { param([Parameter(Mandatory)] [string] $Name) @{} }
                function Set-TargetResource { param([Parameter(Mandatory)] [string] $Name) }
                function Test-TargetResource { param([Parameter(Mandatory)] [string] $Name) $true }

                """;
            await File.WriteAllTextAsync(path, text);
            string uri = new Uri(path).AbsoluteUri;
            await using var server = new NativeServer();
            await server.InitializeAsync();
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text, languageId = "powershell" } });

            await SpecterDiagnosticsAsync(server, uri).WaitAsync(TimeSpan.FromSeconds(30));
            await server.ShutdownAsync();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WorkspaceDiagnosticsIncludeSpecterFindingsForClosedFilesByDefault()
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"workspace-rules-{Guid.NewGuid():N}"));
        try
        {
            string path = Path.Combine(root.FullName, "closed.ps1");
            await File.WriteAllTextAsync(path, "gci\n");
            await using var server = new NativeServer();
            await InitializeWorkspaceDiagnosticsAsync(server, [root], optIn: null);

            var report = Assert.Single((await server.RequestAsync("workspace/diagnostic", new { previousResultIds = Array.Empty<object>() }))
                .GetProperty("items").EnumerateArray());
            Assert.Equal(new Uri(path).AbsoluteUri, report.GetProperty("uri").GetString());
            var finding = Assert.Single(report.GetProperty("items").EnumerateArray());
            Assert.Equal("Specter", finding.GetProperty("source").GetString());
            Assert.Equal("AvoidUsingCmdletAliases", finding.GetProperty("code").GetString());
            await server.ShutdownAsync();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<JsonElement[]> SpecterDiagnosticsAsync(NativeServer server, string uri) =>
        [.. (await server.RequestAsync("textDocument/diagnostic", new { textDocument = new { uri } }))
            .GetProperty("items").EnumerateArray().Where(static item => item.GetProperty("source").GetString() == "Specter")];
}
