using System.Text;
using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData("utf-16", false)]
    [InlineData("utf-8", true)]
    public async Task ScriptParameterDefinitionUsesExactRangesAndTheCurrentBuffer(string encoding, bool fileBacked)
    {
        const string signature = "param([Alias('é😀')][string] $Name)";
        const string body = "if ($true) { 'é😀'; $nAME }";
        const string text = signature + "\r\n" + body;
        var directory = fileBacked
            ? Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"script-parameter-{Guid.NewGuid():N}"))
            : null;
        try
        {
            string? path = directory is null ? null : Path.Combine(directory.FullName, "script.ps1");
            string uri = path is null ? "untitled:ScriptParameterDefinition" : new Uri(path).AbsoluteUri;
            if (path is not null)
                await File.WriteAllTextAsync(path, text);

            var textDocument = new { uri };
            await using var server = new NativeServer();
            await InitializePositionEncodingAsync(server, [encoding], encoding);
            await server.SendAsync("textDocument/didOpen", null, new
            {
                textDocument = new { uri, version = 1, text = path is null ? text : await File.ReadAllTextAsync(path) },
            });

            int Column(string line, string token) =>
                encoding == "utf-8" ? Encoding.UTF8.GetByteCount(line.AsSpan(0, line.IndexOf(token, StringComparison.Ordinal))) :
                    line.IndexOf(token, StringComparison.Ordinal);
            int declaration = Column(signature, "$Name");
            int use = Column(body, "$nAME");
            Task<JsonElement> Navigate(string method, int line, int character) =>
                server.RequestAsync($"textDocument/{method}", new { textDocument, position = new { line, character } });
            Task Edit(int version, string updated) => server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri, version },
                contentChanges = new[] { new { text = updated } },
            });

            CheckLocation(await Navigate("definition", 1, use), uri, Range(0, declaration, 0, declaration + 5));
            Assert.Equal(JsonValueKind.Null, (await Navigate("definition", 1, use + 5)).ValueKind);
            Assert.Equal(JsonValueKind.Null, (await Navigate("declaration", 1, use)).ValueKind);

            await Edit(2, "\r\n" + text);
            CheckLocation(await Navigate("definition", 2, use + 1), uri, Range(1, declaration, 1, declaration + 5));
            await Edit(3, "\r\n" + text.Replace("$Name", "$Other", StringComparison.Ordinal));
            Assert.Equal(JsonValueKind.Null, (await Navigate("definition", 2, use)).ValueKind);
            if (path is not null)
                Assert.Equal(text, await File.ReadAllTextAsync(path));
            await server.ShutdownAsync();
        }
        finally
        {
            directory?.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ScriptParameterDefinitionDeclinesUnsafeAnalysis()
    {
        (string Text, int UseLine)[] scripts =
        [
            ("param($Name, $NAME)\n$Name", 1),
            ("param($script:Name)\n$Name", 1),
            ("param(${Name})\n$Name", 1),
            ("param($Name) dynamicparam {} end {\n$Name\n}", 1),
            ("param($Name)\nfunction Nested { $Name }", 1),
            ("param($Name)\nWrite-Output { $Name }", 1),
            ("param($Name)\n\"$Name\"", 1),
            ("param($Name)\n$Name\n& $command", 1),
            ("param($Name)\n$Name\n. $scriptPath", 1),
            ("param($Name)\n$Name\nInvoke-Expression $command", 1),
            ("param($Name)\n$Name\nif (", 1),
            ("using module './unsafe.psm1'\nparam($Name)\n$Name", 2),
        ];
        await using var server = new NativeServer();
        await server.InitializeAsync();
        for (int i = 0; i < scripts.Length; i++)
        {
            var (text, line) = scripts[i];
            int character = text.Split('\n')[line].IndexOf("$Name", StringComparison.Ordinal) + 1;
            var textDocument = new { uri = $"untitled:DeclineScriptParameterDefinition{i}" };
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { textDocument.uri, version = 1, text } });
            Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("textDocument/definition", new
            {
                textDocument, position = new { line, character },
            })).ValueKind);
        }
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("utf-16")]
    [InlineData("utf-8")]
    public async Task LocalParameterBodyDefinitionUsesExactRangesAndTheCurrentBuffer(string encoding)
    {
        const string uri = "untitled:LocalParameterBodyDefinition";
        string[] lines =
        [
            "'é😀'; function Show-Header([string] $Name = 'default') { 'é😀'; $nAME }",
            "function Show-Block {",
            "    param([Alias('é😀')][string] ${Nämä})",
            "    process { 'é😀'; $NÄMÄ }",
            "}",
            "Show-Header -Name 'argument'",
        ];
        string text = string.Join("\r\n", lines);
        var textDocument = new { uri };
        await using var server = new NativeServer();
        await InitializePositionEncodingAsync(server, [encoding], encoding);
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });

        int Column(int line, int index) => encoding == "utf-8" ? Encoding.UTF8.GetByteCount(lines[line].AsSpan(0, index)) : index;
        int Start(int line, string token) => Column(line, lines[line].IndexOf(token, StringComparison.Ordinal));
        int End(int line, string token) => Column(line, lines[line].IndexOf(token, StringComparison.Ordinal) + token.Length);
        object Span(int line, string token) => Range(line, Start(line, token), line, End(line, token));
        Task<JsonElement> Navigate(string method, int line, int character) =>
            server.RequestAsync($"textDocument/{method}", new { textDocument, position = new { line, character } });

        var headerSpan = Span(0, "$Name");
        var blockSpan = Span(2, "${Nämä}");
        CheckLocation(await Navigate("definition", 0, Start(0, "$nAME")), uri, headerSpan);
        CheckLocation(await Navigate("definition", 3, Start(3, "$NÄMÄ") + 1), uri, blockSpan);
        CheckLocation(await Navigate("definition", 5, Start(5, "-Name") + 1), uri, headerSpan);
        Assert.Equal(JsonValueKind.Null, (await Navigate("definition", 3, End(3, "$NÄMÄ"))).ValueKind);
        Assert.Equal(JsonValueKind.Null, (await Navigate("declaration", 3, Start(3, "$NÄMÄ"))).ValueKind);
        Assert.Equal(JsonValueKind.Null, (await Navigate("hover", 3, Start(3, "$NÄMÄ"))).ValueKind);
        var references = await server.RequestAsync("textDocument/references", new
        {
            textDocument, position = new { line = 3, character = Start(3, "$NÄMÄ") }, context = new { includeDeclaration = true },
        });
        Assert.Equal(2, references.GetArrayLength());
        CheckLocation(references[0], uri, blockSpan);
        CheckLocation(references[1], uri, Span(3, "$NÄMÄ"));

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { text = text.Replace("${Nämä}", "$Other", StringComparison.Ordinal) } },
        });
        Assert.Equal(JsonValueKind.Null, (await Navigate("definition", 3, Start(3, "$NÄMÄ"))).ValueKind);
        CheckLocation(await Navigate("definition", 0, Start(0, "$nAME")), uri, headerSpan);
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task LocalParameterBodyDefinitionDeclinesNonDirectOrNonOrdinaryUses()
    {
        const string text = """
            function Show-Example {
                param([ValidateScript({ $Name })] $Name = $Name)
                Write-Output { $Name }
                function Nested($Name) { $Name }
                Write-Output $script:Name $local:Name $env:Name $using:Name @Name
                Write-Output "${Name} $($Name)"
                Write-Output ${Name} '$Name' $Unknown
                $Name # $Name
            }
            $Name
            """;
        string[] lines = text.Split('\n');
        var textDocument = new { uri = "file:///local-parameter-body-definition.ps1" };
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { textDocument.uri, version = 1, text } });

        Task<JsonElement> Definition(int line, int character) =>
            server.RequestAsync("textDocument/definition", new { textDocument, position = new { line, character } });

        int declaration = lines[1].IndexOf("$Name =", StringComparison.Ordinal);
        CheckLocation(await Definition(7, lines[7].IndexOf("$Name", StringComparison.Ordinal)), textDocument.uri,
            Range(1, declaration, 1, declaration + "$Name".Length));
        foreach (var (line, token) in new[]
        {
            (1, "$Name }"), (1, "$Name)"), (2, "$Name"), (3, "$Name }"), (4, "$script:Name"), (4, "$local:Name"),
            (4, "$env:Name"), (4, "$using:Name"), (4, "@Name"), (5, "${Name}"), (5, "$Name"),
            (6, "${Name}"), (6, "$Name"), (6, "$Unknown"), (7, "$Name"), (9, "$Name"),
        })
        {
            int point = lines[line].LastIndexOf(token, StringComparison.Ordinal);
            Assert.True(point >= 0);
            Assert.Equal(JsonValueKind.Null, (await Definition(line, point)).ValueKind);
        }
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task LocalParameterBodyDefinitionDeclinesAmbiguousAndUnsafeAnalysis()
    {
        string[] scripts =
        [
            "function Show-Example($Name) {\n$Name\n}\nfunction show-example($Name) {}",
            "function Show-Example($Name) {\n$Name\n}\nfunction script:Show-Example($Name) {}",
            "function Show-Example($Name) {\n$Name\n}\nfunction Outer { function Show-Example {} }",
            "if ($true) { function Show-Example($Name) {\n$Name\n} }",
            "function Show-Example($Name, $NAME) {\n$Name\n}",
            "function Show-Example($env:Name) {\n$Name\n}",
            "function Show-Example { param($Name) dynamicparam {} process {\n$Name\n} }",
            "function Show-Example($Name) {\n$Name\n& $command }",
            "function Show-Example($Name) {\n$Name\n}\n. \"$PSScriptRoot/other.ps1\"",
            "function Show-Example($Name) {\n$Name\n}\nInvoke-Expression $command",
            "function Show-Example($Name) {\n$Name\n",
            "function Show-Example($Name) {\n$Name\n}\nusing module './unsafe.psm1'",
        ];
        await using var server = new NativeServer();
        await server.InitializeAsync();
        for (int i = 0; i < scripts.Length; i++)
        {
            var textDocument = new { uri = $"untitled:DeclineParameterBodyDefinition{i}" };
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { textDocument.uri, version = 1, text = scripts[i] } });
            Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("textDocument/definition", new
            {
                textDocument, position = new { line = 1, character = 1 },
            })).ValueKind);
        }
        await server.ShutdownAsync();
    }
}
