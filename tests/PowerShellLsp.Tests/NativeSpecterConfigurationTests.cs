using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData("specter.json", """{"Rules":{"PS/AvoidUsingCmdletAliases":{"Enable":false}}}""")]
    [InlineData("specter.psd1", "@{ Rules = @{ 'PS/AvoidUsingCmdletAliases' = @{ Enable = $false } } }")]
    public async Task SpecterConfigurationRefreshesWithoutChangingTheScript(string name, string configuration)
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-");
        try
        {
            string path = Path.Combine(directory.FullName, "example.ps1");
            string uri = new Uri(path).AbsoluteUri;
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text = "gci\n" } });
            Assert.Single(await SpecterDiagnosticsAsync(server, uri));
            string settings = Path.Combine(directory.FullName, name);
            await File.WriteAllTextAsync(settings, configuration);
            Assert.Empty(await SpecterDiagnosticsAsync(server, uri));
            File.Delete(settings);
            Assert.Single(await SpecterDiagnosticsAsync(server, uri));
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(".ps1")]
    [InlineData(".psm1")]
    [InlineData(".psd1")]
    public async Task FormattingUsesEditorConfigAndSpecterOverridesAndRefreshes(string extension)
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-format-");
        try
        {
            string path = Path.Combine(directory.FullName, "example" + extension);
            string uri = new Uri(path).AbsoluteUri;
            const string text = "if ($true) {\n$x = 1\n}\n";
            await File.WriteAllTextAsync(path, text);
            string editorConfig = Path.Combine(directory.FullName, ".editorconfig");
            await File.WriteAllTextAsync(editorConfig, """
                root = true
                [*]
                indent_style = tab
                indent_size = 8
                [*.{ps1,psm1,psd1}]
                indent_style = space
                indent_size = 2
                """);
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text } });
            async Task<string> Format()
            {
                var edits = await server.RequestAsync("textDocument/formatting", new
                {
                    textDocument = new { uri },
                    options = new { tabSize = 4, insertSpaces = false },
                });
                return ApplyFormattingEdits(text, edits);
            }
            Assert.Equal("if ($true) {\n  $x = 1\n}\n", await Format());
            await File.WriteAllTextAsync(editorConfig, """
                root = true
                [*.{ps1,psm1,psd1}]
                indent_style = space
                indent_size = 2
                powershell_indent_size = 3
                """);
            Assert.Equal("if ($true) {\n   $x = 1\n}\n", await Format());
            string settings = Path.Combine(directory.FullName, "specter.json");
            await File.WriteAllTextAsync(settings, """
                {"Rules":{"PS/UseConsistentIndentation":{"IndentationSize":6,"UseTabs":false}}}
                """);
            Assert.Equal("if ($true) {\n      $x = 1\n}\n", await Format());
            await File.WriteAllTextAsync(settings, """
                {"Rules":{"PS/UseConsistentIndentation":{"Enable":false}}}
                """);
            Assert.Equal(text, await Format());
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    private const string PresetScript = "if ($true)\n{\nWrite-Output 1\n}\nelse {\nWrite-Output 2\n}\n";
    private const string OtbsFormatted = "if ($true) {\n    Write-Output 1\n} else {\n    Write-Output 2\n}\n";
    private const string AllmanFormatted = "if ($true)\n{\n    Write-Output 1\n}\nelse\n{\n    Write-Output 2\n}\n";
    private const string StroustrupFormatted = "if ($true) {\n    Write-Output 1\n}\nelse {\n    Write-Output 2\n}\n";

    [Theory]
    [InlineData("specter.json", """{"Preset":"OTBS"}""", OtbsFormatted)]
    [InlineData("specter.json", """{"Preset":"allman"}""", AllmanFormatted)]
    [InlineData("specter.psd1", "@{ Preset = 'Stroustrup' }", StroustrupFormatted)]
    public async Task FormattingAppliesSpecterPreset(string name, string configuration, string expected)
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-preset-");
        try
        {
            string uri = new Uri(Path.Combine(directory.FullName, "example.ps1")).AbsoluteUri;
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, name), configuration);
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text = PresetScript } });
            Assert.Equal(expected, await FormatPresetScriptAsync(server, uri));
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task FormattingPresetSettingYieldsToSpecterPresetAndRuleSettings()
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-preset-setting-");
        try
        {
            string uri = new Uri(Path.Combine(directory.FullName, "example.ps1")).AbsoluteUri;
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri,
                initializationOptions: new { formattingPreset = "Allman" });
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text = PresetScript } });
            Assert.Equal(AllmanFormatted, await FormatPresetScriptAsync(server, uri));
            await server.SendAsync("workspace/didChangeConfiguration", null, new { settings = new { formattingPreset = "otbs" } });
            Assert.Equal(OtbsFormatted, await FormatPresetScriptAsync(server, uri));

            string settings = Path.Combine(directory.FullName, "specter.json");
            await File.WriteAllTextAsync(settings, """{"Preset":"Stroustrup"}""");
            Assert.Equal(StroustrupFormatted, await FormatPresetScriptAsync(server, uri));
            await File.WriteAllTextAsync(settings, """{"Rules":{"PS/PlaceOpenBrace":{"OnSameLine":false}}}""");
            Assert.Equal("if ($true)\n{\n    Write-Output 1\n} else\n{\n    Write-Output 2\n}\n",
                await FormatPresetScriptAsync(server, uri));
            await File.WriteAllTextAsync(settings, """{"Preset":"OTBS","Rules":{"PS/PlaceCloseBrace":{"NewLineAfter":true}}}""");
            Assert.Equal(StroustrupFormatted, await FormatPresetScriptAsync(server, uri));
            await server.SendAsync("workspace/didChangeConfiguration", null, new { settings = new { formattingPreset = "" } });
            File.Delete(settings);
            Assert.Equal(StroustrupFormatted, await FormatPresetScriptAsync(server, uri));

            await File.WriteAllTextAsync(settings, """{"Preset":"K&R"}""");
            await server.SendAsync("textDocument/formatting", 100, new
            {
                textDocument = new { uri }, options = new { tabSize = 4, insertSpaces = true },
            });
            Assert.Equal(-32803, (await ReadResponseAsync(server, 100)).GetProperty("error").GetProperty("code").GetInt32());
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    private static async Task<string> FormatPresetScriptAsync(NativeServer server, string uri) =>
        ApplyFormattingEdits(PresetScript, await server.RequestAsync("textDocument/formatting", new
        {
            textDocument = new { uri },
            options = new { tabSize = 4, insertSpaces = true },
        }));

    [Fact]
    public async Task SpecterExplicitPathOverridesDiscoveryAndReportsInvalidFormattingConfiguration()
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-explicit-");
        try
        {
            string uri = new Uri(Path.Combine(directory.FullName, "example.ps1")).AbsoluteUri;
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "specter.json"), """{"BuiltinRulePreference":"none"}""");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "custom.json"), "{}");
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            await server.SendAsync("workspace/didChangeConfiguration", null,
                new { settings = new { specterConfigurationPath = "custom.json" } });
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text = "gci\n" } });
            Assert.Single(await SpecterDiagnosticsAsync(server, uri));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "custom.json"), "{ invalid json");
            await server.SendAsync("textDocument/diagnostic", 101, new { textDocument = new { uri } });
            Assert.Equal(-32803, (await ReadResponseAsync(server, 101)).GetProperty("error").GetProperty("code").GetInt32());
            await server.SendAsync("textDocument/formatting", 100, new
            {
                textDocument = new { uri }, options = new { tabSize = 4, insertSpaces = true },
            });
            Assert.Equal(-32803, (await ReadResponseAsync(server, 100)).GetProperty("error").GetProperty("code").GetInt32());
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task SpecterBraceCorrectionUsesItsOwnRangeAndPreservesCrlf()
    {
        var directory = Directory.CreateTempSubdirectory("pow-brace-correction-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "specter.json"),
                """{"Rules":{"PS/PlaceOpenBrace":{"Enable":true,"NewLineAfter":true}}}""");
            string uri = new Uri(Path.Combine(directory.FullName, "sample.ps1")).AbsoluteUri;
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            await server.SendAsync("textDocument/didOpen", null, new
            {
                textDocument = new { uri, version = 1, languageId = "powershell", text = "if ($true) { 42\r\n}\r\n" },
            });
            var finding = Assert.Single(await SpecterDiagnosticsAsync(server, uri),
                item => item.GetProperty("code").GetString() == "PlaceOpenBrace");
            Assert.Equal(JsonSerializer.Serialize(Range(0, 11, 0, 12)), finding.GetProperty("range").GetRawText());
            var correction = Assert.Single(finding.GetProperty("data").GetProperty("corrections").EnumerateArray());
            Assert.Contains("new line after open brace", correction.GetProperty("title").GetString());
            Assert.Equal(JsonSerializer.Serialize(Range(0, 12, 0, 12)), correction.GetProperty("range").GetRawText());
            Assert.Equal("\r\n", correction.GetProperty("newText").GetString());
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("PlaceOpenBrace", """{"Enable":true,"NewLineAfter":false}""",
        "if ($true) # keep\n{ 42\n}\n", "if ($true) { # keep\n 42\n}\n")]
    [InlineData("UseCompatibleSyntax", """{"Enable":true,"TargetVersions":["5.1"]}""",
        "$value = 1 + ($true ? 2 : 3)\n", "$value = 1 + ($(if ($true) { 2 } else { 3 }))\n")]
    public async Task SpecterQuickFixPreservesExecutableCode(string rule, string configuration, string text, string expected)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        Assert.Equal(expected, ApplyFormattingEdits(text, await ConfiguredRuleEditsAsync(server, rule, configuration, text)));
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SpecterHelpCorrectionUsesSnippetsOnlyWhenSupported(bool snippetEdits)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(snippetEdits: snippetEdits);
        var edits = await ConfiguredRuleEditsAsync(server, "ProvideCommentHelp",
            """{"Enable":true,"ExportedOnly":false,"VSCodeSnippetCorrection":true}""", "function Get-Example {}\n");
        var edit = Assert.Single(edits.EnumerateArray());
        if (snippetEdits)
        {
            Assert.Contains("${1:Short description}", edit.GetProperty("snippet").GetProperty("value").GetString());
            Assert.False(edit.TryGetProperty("newText", out _));
        }
        else
        {
            Assert.Contains("Short description", edit.GetProperty("newText").GetString());
            Assert.DoesNotContain("${", edit.GetProperty("newText").GetString());
            Assert.False(edit.TryGetProperty("snippet", out _));
        }
        await server.ShutdownAsync();
    }

    private static async Task<JsonElement> ConfiguredRuleEditsAsync(NativeServer server, string rule, string configuration, string text)
    {
        var directory = Directory.CreateTempSubdirectory("pow-rule-fix-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "specter.json"),
                $$$"""{"Rules":{"PS/{{{rule}}}":{{{configuration}}}}}""");
            string uri = new Uri(Path.Combine(directory.FullName, "sample.ps1")).AbsoluteUri;
            string root = new Uri(directory.FullName).AbsoluteUri;
            await server.SendAsync("workspace/didChangeWorkspaceFolders", null,
                new { @event = new { added = new[] { new { uri = root, name = "rules" } }, removed = Array.Empty<object>() } });
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text } });
            return await RequestSpecterQuickFixEditsAsync(server, uri, rule);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task EditorConfigCanDisableTrailingWhitespaceRuleAndFormatting()
    {
        var directory = Directory.CreateTempSubdirectory("pow-editorconfig-trim-");
        try
        {
            string path = Path.Combine(directory.FullName, "example.ps1");
            string uri = new Uri(path).AbsoluteUri;
            const string text = "Write-Output 1  \n";
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, ".editorconfig"),
                "root=true\n[*.ps1]\ntrim_trailing_whitespace=false\n");
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text } });
            Assert.DoesNotContain(await SpecterDiagnosticsAsync(server, uri),
                item => item.GetProperty("code").GetString() == "AvoidTrailingWhitespace");
            var edits = await server.RequestAsync("textDocument/formatting", new
            {
                textDocument = new { uri }, options = new { tabSize = 4, insertSpaces = true },
            });
            Assert.Equal(text, ApplyFormattingEdits(text, edits));
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task SpecterRuleSettingsConfigureDeferredRulesReplaceListsAndExcludePaths()
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-rules-");
        try
        {
            string uri = new Uri(Path.Combine(directory.FullName, "generated.ps1")).AbsoluteUri;
            string settings = Path.Combine(directory.FullName, "specter.json");
            const string text = "function Get-Data {\ngci\n}\n";
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text } });
            async Task<string?[]> Codes() =>
                [.. (await SpecterDiagnosticsAsync(server, uri)).Select(static item => item.GetProperty("code").GetString())];

            await File.WriteAllTextAsync(settings, """
                {"Rules":{"PS/AvoidUsingCmdletAliases":{"AllowList":["gci"]},"PS/UseSingularNouns":{"NounAllowList":[]}}}
                """);
            var codes = await Codes();
            Assert.DoesNotContain("AvoidUsingCmdletAliases", codes);
            Assert.Contains("UseSingularNouns", codes);

            await File.WriteAllTextAsync(settings, """
                {"Rules":{
                  "PS/AvoidUsingCmdletAliases":{"ExcludePaths":["**/generated.ps1"]},
                  "PS/UseConsistentIndentation":{"ExcludePaths":["**/generated.ps1"]}
                }}
                """);
            Assert.DoesNotContain("AvoidUsingCmdletAliases", await Codes());
            var edits = await server.RequestAsync("textDocument/formatting", new
            {
                textDocument = new { uri }, options = new { tabSize = 4, insertSpaces = true },
            });
            Assert.Equal(text, ApplyFormattingEdits(text, edits));
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task FormattingAlignsAssignmentsAfterIndentationDespiteManyEditorConfigProperties()
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-align-");
        try
        {
            string uri = new Uri(Path.Combine(directory.FullName, "example.ps1")).AbsoluteUri;
            const string text = "$h = @{\n  a = 1\n        bbbb = 2\n}\n";
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, ".editorconfig"),
                "root=true\n[*]\n" + string.Concat(Enumerable.Range(0, 300).Select(static i => $"unrelated_{i}=x\n")));
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text } });
            var edits = await server.RequestAsync("textDocument/formatting", new
            {
                textDocument = new { uri }, options = new { tabSize = 4, insertSpaces = true },
            });
            Assert.Equal("$h = @{\n    a    = 1\n    bbbb = 2\n}\n", ApplyFormattingEdits(text, edits));
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingTheSpecterPathUpdatesDiagnostics(bool pull)
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-setting-");
        try
        {
            string uri = new Uri(Path.Combine(directory.FullName, "example.ps1")).AbsoluteUri;
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "custom.json"),
                """{"Rules":{"PS/AvoidUsingCmdletAliases":{"Enable":false}}}""");
            await using var server = new NativeServer();
            await server.InitializeAsync(pullDiagnostics: pull, rootUri: new Uri(directory.FullName).AbsoluteUri,
                diagnosticsRefresh: pull);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text = "gci\n" } });
            if (!pull)
                Assert.NotEmpty((await server.ReadPublishedDiagnosticsAsync()).GetProperty("diagnostics").EnumerateArray());
            await server.SendAsync("workspace/didChangeConfiguration", null,
                new { settings = new { specterConfigurationPath = "custom.json" } });
            if (pull)
            {
                var request = await server.ReadAsync();
                Assert.Equal("workspace/diagnostic/refresh", request.GetProperty("method").GetString());
            }
            else
                Assert.Empty((await server.ReadPublishedDiagnosticsAsync()).GetProperty("diagnostics").EnumerateArray());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task SpecialConfigurationFilesDoNotBlockAndRulePreferenceIgnoresCase()
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-special-");
        try
        {
            string uri = new Uri(Path.Combine(directory.FullName, "example.ps1")).AbsoluteUri;
            if (!OperatingSystem.IsWindows())
            {
                using var mkfifo = System.Diagnostics.Process.Start("mkfifo", [Path.Combine(directory.FullName, ".editorconfig")]);
                await mkfifo.WaitForExitAsync();
                Assert.Equal(0, mkfifo.ExitCode);
            }
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "specter.psd1"), "@{ BuiltinRulePreference = 'None' }");
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text = "gci\n" } });
            Assert.Empty(await SpecterDiagnosticsAsync(server, uri));
            await server.ShutdownAsync();
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task OverlappingCorrectionsRespectDisjointFormattingRanges()
    {
        const string text = "if($true){# comment\n$x=1\n}\nforeach($x in 1,2){\n$x|%{$_}\n}\n";
        const string expected = "if ($true) {\n    # comment\n    $x = 1\n}\nforeach ($x in 1, 2) {\n    $x | % { $_ }\n}\n";
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, languageId = "powershell", text } });
        var edits = await server.RequestAsync("textDocument/rangesFormatting", new
        {
            textDocument = new { uri = Uri }, options = new { tabSize = 4, insertSpaces = true },
            ranges = new[] { Range(0, 0, 2, 0), Range(3, 0, 5, 0) },
        });
        Assert.Equal(expected, ApplyFormattingEdits(text, edits));
        await server.ShutdownAsync();
    }

    private static string ApplyFormattingEdits(string text, JsonElement edits)
    {
        var snapshot = new TextSnapshot(1, text);
        foreach (var edit in edits.EnumerateArray().Reverse())
        {
            var range = edit.GetProperty("range");
            var start = range.GetProperty("start");
            var end = range.GetProperty("end");
            int first = snapshot.OffsetAt(new(start.GetProperty("line").GetInt32(), start.GetProperty("character").GetInt32()));
            int last = snapshot.OffsetAt(new(end.GetProperty("line").GetInt32(), end.GetProperty("character").GetInt32()));
            text = text.Remove(first, last - first).Insert(first, edit.GetProperty("newText").GetString()!);
        }
        return text;
    }

    [Fact]
    public async Task SpecterConfigurationBatchReadsEachFileOnlyOnce()
    {
        var directory = Directory.CreateTempSubdirectory("pow-specter-batch-");
        try
        {
            string settings = Path.Combine(directory.FullName, "specter.json");
            string editor = Path.Combine(directory.FullName, ".editorconfig");
            await File.WriteAllTextAsync(settings, "{}");
            await File.WriteAllTextAsync(editor, "root=true\n[*.ps1]\nindent_size=2\n");
            var batch = new SpecterConfiguration(null, [directory.FullName]);
            var first = batch.ForFile(Path.Combine(directory.FullName, "first.ps1"));
            await File.WriteAllTextAsync(settings, """{"BuiltinRulePreference":"none"}""");
            await File.WriteAllTextAsync(editor, "root=true\n[*.ps1]\nindent_size=6\n");
            var second = batch.ForFile(Path.Combine(directory.FullName, "second.ps1"));
            Assert.Equal(first.Text, second.Text);
            Assert.Equal("2", second.EditorConfig!["indent_size"]);
            var fresh = new SpecterConfiguration(null, [directory.FullName]).ForFile(Path.Combine(directory.FullName, "first.ps1"));
            Assert.NotEqual(first.Text, fresh.Text);
            Assert.Equal("6", fresh.EditorConfig!["indent_size"]);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task WorkspaceDiagnosticsRefreshCachedOpenAndClosedFilesWhenSpecterChanges()
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"pow-specter-workspace-{Guid.NewGuid():N}"));
        try
        {
            string open = Path.Combine(root.FullName, "open.ps1");
            string closed = Path.Combine(root.FullName, "closed.ps1");
            await File.WriteAllTextAsync(open, "gci\n");
            await File.WriteAllTextAsync(closed, "gci\n");
            await using var server = new NativeServer();
            await InitializeWorkspaceDiagnosticsAsync(server, [root], optIn: null);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = new Uri(open).AbsoluteUri, version = 1, languageId = "powershell", text = "gci\n" } });
            async Task<JsonElement[]> Pull() =>
                (await server.RequestAsync("workspace/diagnostic", new { previousResultIds = Array.Empty<object>() }))
                    .GetProperty("items").EnumerateArray().ToArray();
            var before = await Pull();
            Assert.Equal(2, before.Length);
            Assert.All(before, item => Assert.Contains(item.GetProperty("items").EnumerateArray(),
                finding => finding.GetProperty("code").GetString() == "AvoidUsingCmdletAliases"));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "specter.json"),
                """{"Rules":{"PS/AvoidUsingCmdletAliases":{"Enable":false}}}""");
            var after = await Pull();
            Assert.Equal(2, after.Length);
            Assert.All(after, item => Assert.DoesNotContain(item.GetProperty("items").EnumerateArray(),
                finding => finding.GetProperty("code").GetString() == "AvoidUsingCmdletAliases"));
            await server.ShutdownAsync();
        }
        finally { root.Delete(true); }
    }
}
