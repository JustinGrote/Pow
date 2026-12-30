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
        var data = finding.GetProperty("data");
        var node = data.GetProperty("astNode");
        Assert.Equal("StringConstantExpressionAst", node.GetProperty("kind").GetString());
        Assert.Equal(finding.GetProperty("range").GetRawText(), node.GetProperty("range").GetRawText());
        Assert.Equal("Get-ChildItem", Assert.Single(data.GetProperty("corrections").EnumerateArray()).GetProperty("newText").GetString());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = "using module ./missing.psm1\ngci\n" } },
        });
        Assert.Empty(await SpecterDiagnosticsAsync(server, Uri));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task SpecterWhitespaceCorrectionUsesCurrentVersionAndNegotiatedPositions()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(positionEncodings: ["utf-8"]);
        var textDocument = new { uri = Uri };
        const string text = "$null = @'\r\npreserve  \r\n'@\r\n# \U0001F600  \r\n";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });
        var finding = Assert.Single(await SpecterDiagnosticsAsync(server, Uri),
            item => item.GetProperty("code").GetString() == "AvoidTrailingWhitespace");
        var range = finding.GetProperty("range");
        Assert.Equal(JsonSerializer.Serialize(Range(3, 6, 3, 8)), range.GetRawText());
        var correction = Assert.Single(finding.GetProperty("data").GetProperty("corrections").EnumerateArray());
        Assert.Equal(range.GetRawText(), correction.GetProperty("range").GetRawText());
        Assert.Equal("", correction.GetProperty("newText").GetString());

        var request = new { textDocument, range, context = new { diagnostics = new[] { finding }, only = new[] { "quickfix" } } };
        var fix = Assert.Single((await server.RequestAsync("textDocument/codeAction", request)).EnumerateArray());
        Assert.Equal(correction.GetProperty("title").GetString(), fix.GetProperty("title").GetString());
        var change = Assert.Single(fix.GetProperty("edit").GetProperty("documentChanges").EnumerateArray());
        Assert.Equal(1, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        var edit = Assert.Single(change.GetProperty("edits").EnumerateArray());
        Assert.Equal(range.GetRawText(), edit.GetProperty("range").GetRawText());
        Assert.Equal("", edit.GetProperty("newText").GetString());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = text + "# new line\r\n" } },
        });
        Assert.Empty((await server.RequestAsync("textDocument/codeAction", request)).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task SpecterAndDelimiterQuickFixesCoexistOnPartialParse()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null, new
        {
            textDocument = new { uri = Uri, version = 1, languageId = "powershell", text = "gci\nif ($true) {" },
        });
        var actions = await server.RequestAsync("textDocument/codeAction", new
        {
            textDocument = new { uri = Uri }, range = Range(0, 0, 1, 12), context = new { only = new[] { "quickfix" } },
        });
        Assert.Equal(new[] { "Replace gci with Get-ChildItem", "Insert closing brace at end of file" },
            actions.EnumerateArray().Select(action => action.GetProperty("title").GetString()));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task MisleadingBacktickQuickFixRemovesOnlyTheSpacesAfterTheBacktick()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        const string header = "$null = @'\r\npreserve `  \r\n'@\r\n";
        const string text = header + "Write-Output `  \r\n  42\r\n";
        await server.SendAsync("textDocument/didOpen", null, new
        {
            textDocument = new { uri = Uri, version = 1, languageId = "powershell", text },
        });
        var edits = await RequestSpecterQuickFixEditsAsync(server, Uri, "MisleadingBacktick");
        Assert.Equal(header + "Write-Output `\r\n  42\r\n", ApplyFormattingEdits(text, edits));
        await server.ShutdownAsync();
    }

    private static async Task<JsonElement> RequestSpecterQuickFixEditsAsync(NativeServer server, string uri, string code)
    {
        var finding = Assert.Single(await SpecterDiagnosticsAsync(server, uri), item => item.GetProperty("code").GetString() == code);
        var action = Assert.Single((await server.RequestAsync("textDocument/codeAction", new
        {
            textDocument = new { uri }, range = finding.GetProperty("range"),
            context = new { diagnostics = new[] { finding }, only = new[] { "quickfix" } },
        })).EnumerateArray());
        return Assert.Single(action.GetProperty("edit").GetProperty("documentChanges").EnumerateArray()).GetProperty("edits");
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

            // Disabling ignores paths, even ones that are not valid.
            await server.SendAsync("powershell/setRunspaceRules", null, new { enabled = false, rulePaths = new[] { rules, "relative.psm1" } });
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
                    [System.Threading.Thread]::Sleep(30000)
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
    public async Task CanceledWorkspaceDiagnosticsKeepFinishedFiles()
    {
        var parent = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"workspace-partial-{Guid.NewGuid():N}"));
        try
        {
            var root = parent.CreateSubdirectory("workspace");
            string log = Path.Combine(parent.FullName, "runs.log");
            string rules = Path.Combine(parent.FullName, "SlowRule.psm1");
            await File.WriteAllTextAsync(rules, $$"""
                function Measure-Slow {
                    param([System.Management.Automation.Language.ScriptBlockAst] $ScriptBlockAst)
                    [System.IO.File]::AppendAllText('{{log}}', $ScriptBlockAst.Extent.Text.Trim() + [System.Environment]::NewLine)
                    [System.Threading.Thread]::Sleep(3000)
                }
                Export-ModuleMember -Function Measure-Slow
                """);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "a.ps1"), "1\n");
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "b.ps1"), "2\n");
            await using var server = new NativeServer();
            await InitializeWorkspaceDiagnosticsAsync(server, [root], optIn: null);
            await server.SendAsync("powershell/setRunspaceRules", null, new { enabled = true, rulePaths = new[] { rules } });

            // Cancel while the second file is being analyzed.
            await server.SendAsync("workspace/diagnostic", 100, new { previousResultIds = Array.Empty<object>() });
            using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                while (!File.Exists(log) || File.ReadAllLines(log).Length < 2)
                    await Task.Delay(50, wait.Token);
            await server.SendAsync("$/cancelRequest", null, new { id = 100 });
            Assert.Equal(-32800, (await ReadResponseAsync(server, 100)).GetProperty("error").GetProperty("code").GetInt32());

            Assert.Equal(2, (await server.RequestAsync("workspace/diagnostic", new { previousResultIds = Array.Empty<object>() }))
                .GetProperty("items").GetArrayLength());
            string[] runs = File.ReadAllLines(log);
            Assert.Equal(3, runs.Length);
            Assert.Equal(runs[1], runs[2]);
            await server.ShutdownAsync();
        }
        finally
        {
            parent.Delete(recursive: true);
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
