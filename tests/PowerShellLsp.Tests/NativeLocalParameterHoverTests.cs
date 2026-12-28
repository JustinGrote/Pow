using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData("utf-16", 7)]
    [InlineData("utf-8", 10)]
    public async Task LocalParameterHoverUsesDeclarationCasingAndExactArgumentRange(string encoding, int functionStart)
    {
        const string uri = "untitled:LocalParameterHover";
        const string call = "'é😀'; show-example -nAME:'value'";
        const string declaration = "function Show-Example { param([string] $Name) }";
        var textDocument = new { uri };
        await using var server = new NativeServer();
        await InitializePositionEncodingAsync(server, [encoding], encoding);
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri, version = 1, text = $"{declaration}\r\n{call}" } });

        int functionEnd = functionStart + "Show-Example".Length;
        int argumentStart = functionEnd + 1;
        int argumentEnd = argumentStart + "-nAME".Length;
        foreach (int character in new[] { argumentStart, argumentEnd - 1 })
            CheckHover(await HoverAtAsync(character), "PowerShell parameter -Name of Show-Example (this document)",
                argumentStart, argumentEnd);
        foreach (int character in new[] { argumentEnd, argumentEnd + 2 })
            Assert.Equal(JsonValueKind.Null, (await HoverAtAsync(character)).ValueKind);
        CheckHover(await HoverAtAsync(functionStart + 1), "PowerShell function Show-Example (this document)",
            functionStart, functionEnd);

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { text = $"function Show-Example($Other) {{}}\r\n{call}" } },
        });
        Assert.Equal(JsonValueKind.Null, (await HoverAtAsync(argumentStart)).ValueKind);
        await server.ShutdownAsync();

        Task<JsonElement> HoverAtAsync(int character) =>
            server.RequestAsync("textDocument/hover", new { textDocument, position = new { line = 1, character } });

        static void CheckHover(JsonElement hover, string message, int start, int end)
        {
            var contents = hover.GetProperty("contents");
            Assert.Equal("plaintext", contents.GetProperty("kind").GetString());
            Assert.Equal(message, contents.GetProperty("value").GetString());
            Assert.Equal(JsonSerializer.Serialize(Range(1, start, 1, end)), hover.GetProperty("range").GetRawText());
        }
    }

    [Fact]
    public async Task LocalParameterHoverDoesNotGuessBindings()
    {
        const string local = "function Show-Example($Name) {}";
        const string call = "Show-Example -Name";
        var cases = new (string Declaration, string Usage)[]
        {
            ("function Show-Example { param([Alias('Other')] $Name) }", "Show-Example -Other"),
            (local, "Show-Example -Na"),
            (local, "Show-Example @options -Name"),
            (local, "function Nested { Show-Example -Name }"),
            ($"{local}; {local}", call),
            ("function Show-Example { param($Name) dynamicparam {} }", call),
            (local, "& 'Show-Example' -Name"),
            ($"{local}; . \"$PSScriptRoot/other.ps1\"", call),
        };
        await using var server = new NativeServer();
        await server.InitializeAsync();
        for (int i = 0; i < cases.Length; i++)
        {
            var (declaration, usage) = cases[i];
            var textDocument = new { uri = $"untitled:UnresolvedParameterHover{i}" };
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { textDocument.uri, version = 1, text = $"{declaration}\n{usage}" } });
            var hover = await server.RequestAsync("textDocument/hover", new
            {
                textDocument,
                position = new { line = 1, character = usage.LastIndexOf('-') + 1 },
            });
            Assert.Equal(JsonValueKind.Null, hover.ValueKind);
        }
        await server.ShutdownAsync();
    }
}
