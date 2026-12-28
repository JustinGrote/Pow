using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Fact]
    public async Task StandaloneArrayVariablesExpandSafelyAndExpireOnResume()
    {
        await WithStandaloneBreakpointScript("""
            class ArrayVariableProbe : System.Collections.IEnumerable {
                [string] $Marker
                [System.Collections.IEnumerator] GetEnumerator() {
                    [IO.File]::WriteAllText($this.Marker, 'enumerated')
                    throw 'do not enumerate'
                }
                [string] ToString() {
                    [IO.File]::WriteAllText($this.Marker, 'stringified')
                    throw 'do not stringify'
                }
            }
            $probe = [ArrayVariableProbe]::new()
            $probe.Marker = "$PSScriptRoot/unsafe-inspection"
            Add-Member -InputObject $probe -MemberType ScriptProperty -Name Unsafe -Value { [IO.File]::WriteAllText($this.Marker, 'getter') }
            $wrapped = [psobject] ([int[]] @(12, 13))
            $values = [object[]]::new(8)
            $values[0] = 42
            $values[1] = 'text'
            $values[2] = $true
            $values[4] = $wrapped
            $values[5] = $values
            $values[6] = $probe
            $values[7] = [string[]]::new(0)
            $alias = $values
            $scalar = 3.5
            $matrix = [int[,]]::new(2, 2)
            $nonzero = [Array]::CreateInstance([int], [int[]] @(2), [int[]] @(1))
            $firstStop = 1
            $secondStop = 2
            """, async (server, directory, request, setLineBreakpoints, token) =>
        {
            await request("setBreakpoints", setLineBreakpoints([new { line = 28 }, new { line = 29 }]));
            await request("configurationDone", new { });
            await server.WaitForDebugEventAsync("stopped");

            var stack = await request("stackTrace", new { threadId = 1 });
            var frameId = stack.GetProperty("body").GetProperty("stackFrames")[0].GetProperty("id").GetInt32();
            var scopes = await request("scopes", new { frameId });
            int localsReference = VariableReference(scopes.GetProperty("body").GetProperty("scopes")[0]);
            var locals = await ArrayVariablesAsync(request, localsReference);
            JsonElement Local(string name) => Assert.Single(locals, item => item.GetProperty("name").GetString() == name);
            var values = Local("values");
            int reference = VariableReference(values);
            Assert.True(reference > 0);
            Assert.NotEqual(localsReference, reference);
            AssertVariable(values, "values", "[Object[]]", reference);
            AssertVariable(Local("alias"), "alias", "[Object[]]", reference);
            AssertVariable(Local("scalar"), "scalar", "3.5", 0);
            AssertVariable(Local("matrix"), "matrix", "[Int32[,]]", 0);
            AssertVariable(Local("nonzero"), "nonzero", "[Int32[*]]", 0);
            AssertVariable(Local("probe"), "probe", "[ArrayVariableProbe]", 0);

            var children = await ArrayVariablesAsync(request, reference);
            Assert.Equal(8, children.Length);
            int nested = VariableReference(children[4]);
            int empty = VariableReference(children[7]);
            Assert.True(nested > 0);
            Assert.True(empty > 0);
            AssertVariable(children[0], "[0]", "42", 0);
            AssertVariable(children[1], "[1]", "text", 0);
            AssertVariable(children[2], "[2]", "$true", 0);
            AssertVariable(children[3], "[3]", "$null", 0);
            AssertVariable(children[4], "[4]", "[Int32[]]", VariableReference(Local("wrapped")));
            AssertVariable(children[5], "[5]", "[Object[]]", reference);
            AssertVariable(children[6], "[6]", "[ArrayVariableProbe]", 0);
            AssertVariable(children[7], "[7]", "[String[]]", empty);
            Assert.Collection(await ArrayVariablesAsync(request, nested),
                item => AssertVariable(item, "[0]", "12", 0), item => AssertVariable(item, "[1]", "13", 0));
            Assert.Empty(await ArrayVariablesAsync(request, empty));
            Assert.False(File.Exists(Path.Combine(directory, "unsafe-inspection")));

            var watch = (await request("evaluate", new { frameId, expression = "$VaLuEs", context = "watch" })).GetProperty("body");
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new
            {
                result = "[Object[]]",
                variablesReference = reference,
            }), watch), watch.GetRawText());
            await RejectReferenceAsync(0);

            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("stopped");
            await RejectReferenceAsync(reference);
            await RejectReferenceAsync(nested);
            var current = Assert.Single(await ArrayVariablesAsync(request, localsReference),
                item => item.GetProperty("name").GetString() == "values");
            Assert.True(VariableReference(current) > 0);
            Assert.NotEqual(reference, VariableReference(current));

            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");
            await RejectReferenceAsync(VariableReference(current));

            async Task RejectReferenceAsync(int variablesReference)
            {
                var invalid = await server.DebugRequestAsync("variables", new { variablesReference });
                Assert.False(invalid.GetProperty("success").GetBoolean(), invalid.GetRawText());
                Assert.False(invalid.TryGetProperty("body", out _), invalid.GetRawText());
            }
        });
    }

    [Fact]
    public async Task StandaloneArrayVariablesBoundChildrenAndDistinctReferences()
    {
        await WithStandaloneBreakpointScript("""
            $many = [object[]]::new(258)
            for ($i = 0; $i -lt $many.Length; $i++) { $many[$i] = [int[]] @($i) }
            $standalone = [int[]] @(-1)
            $marker = 1
            """, async (server, _, request, setLineBreakpoints, _) =>
        {
            await request("setBreakpoints", setLineBreakpoints([new { line = 4 }]));
            await request("configurationDone", new { });
            await server.WaitForDebugEventAsync("stopped");

            var locals = await ArrayVariablesAsync(request, 1);
            int standalone = VariableReference(Assert.Single(locals, item => item.GetProperty("name").GetString() == "standalone"));
            int many = VariableReference(Assert.Single(locals, item => item.GetProperty("name").GetString() == "many"));
            Assert.True(standalone > 0);
            Assert.True(many > 0);
            var children = await ArrayVariablesAsync(request, many);
            Assert.Equal(256, children.Length);
            Assert.All(children.Select((child, index) => (child, index)),
                pair => AssertVariable(pair.child, $"[{pair.index}]", "[Int32[]]", VariableReference(pair.child)));
            Assert.Equal(0, VariableReference(children[^1]));
            Assert.Equal(256, locals.Concat(children).Select(VariableReference).Where(reference => reference > 0).Distinct().Count());
            int first = VariableReference(children[0]);
            Assert.True(first > 0);
            AssertVariable(Assert.Single(await ArrayVariablesAsync(request, first)), "[0]", "0", 0);
            AssertVariable(Assert.Single(await ArrayVariablesAsync(request, standalone)), "[0]", "-1", 0);
            Assert.Equal(first, VariableReference((await ArrayVariablesAsync(request, many))[0]));

            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StandaloneArrayVariablesPageWithinBoundsAndNegotiateIndexedCounts(bool supportsVariablePaging)
    {
        await WithStandaloneBreakpointScript("""
            $values = [object[]] (0..699)
            for ($i = 0; $i -lt 256; $i++) { $values[$i] = [int[]] @($i) }
            $values[601] = [int[]]::new(0)
            $scalar = 3.5
            $firstStop = 1
            $secondStop = 2
            """, async (server, _, request, setBreakpoints, _) =>
        {
            await request("setBreakpoints", setBreakpoints([new { line = 5 }, new { line = 6 }]));
            await request("configurationDone", new { });
            await server.WaitForDebugEventAsync("stopped");

            var locals = await ArrayVariablesAsync(request, 1);
            var values = Assert.Single(locals, item => item.GetProperty("name").GetString() == "values");
            int variablesReference = VariableReference(values);
            Assert.True(variablesReference > 0);
            AssertVariable(values, "values", "[Object[]]", variablesReference, supportsVariablePaging ? 700 : null);
            foreach (var context in new[] { "watch", "hover" })
            {
                var evaluation = (await request("evaluate", new { frameId = 1, expression = "$values", context })).GetProperty("body");
                var expected = supportsVariablePaging
                    ? JsonSerializer.SerializeToElement(new { result = "[Object[]]", variablesReference, indexedVariables = 700 })
                    : JsonSerializer.SerializeToElement(new { result = "[Object[]]", variablesReference });
                Assert.True(JsonElement.DeepEquals(expected, evaluation), evaluation.GetRawText());
            }
            var scalar = (await request("evaluate", new { expression = "$scalar", context = "watch" })).GetProperty("body");
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new { result = "3.5", variablesReference = 0 }), scalar), scalar.GetRawText());

            var page = await ChildrenAsync(new { variablesReference, filter = "indexed", start = 600, count = 2 });
            Assert.Equal(2, page.Length);
            AssertVariable(page[0], "[600]", "600", 0);
            int nestedReference = VariableReference(page[1]);
            Assert.True(nestedReference > 0);
            AssertVariable(page[1], "[601]", "[Int32[]]", nestedReference, supportsVariablePaging ? 0 : null);
            Assert.Empty(await ArrayVariablesAsync(request, nestedReference));
            AssertVariable(Assert.Single(await ChildrenAsync(new { variablesReference, start = 601, count = 1 })),
                "[601]", "[Int32[]]", nestedReference, supportsVariablePaging ? 0 : null);

            Assert.Empty(await ChildrenAsync(new { variablesReference, filter = "named", start = 600, count = 2 }));
            AssertVariable(Assert.Single(await ChildrenAsync(new { variablesReference, start = 699, count = int.MaxValue })), "[699]", "699", 0);
            Assert.Empty(await ChildrenAsync(new { variablesReference, start = 700 }));
            Assert.Empty(await ChildrenAsync(new { variablesReference, start = int.MaxValue, count = int.MaxValue }));
            foreach (var count in new[] { 0, int.MaxValue })
            {
                var capped = await ChildrenAsync(new { variablesReference, start = 300, count });
                Assert.Equal(256, capped.Length);
                AssertVariable(capped[0], "[300]", "300", 0);
                AssertVariable(capped[^1], "[555]", "555", 0);
            }
            var unpaged = await ArrayVariablesAsync(request, variablesReference);
            Assert.Equal(256, unpaged.Length);
            Assert.Equal(0, VariableReference(unpaged[^1]));
            Assert.False(unpaged[^1].TryGetProperty("indexedVariables", out _));

            await RejectAsync(new { variablesReference, start = -1 }, "'start'");
            await RejectAsync(new { variablesReference, count = -1 }, "'count'");
            await RejectAsync(new { variablesReference, start = 2147483648L }, "'start'");
            await RejectAsync(new { variablesReference, count = 2147483648L }, "'count'");
            await RejectAsync(new { variablesReference, start = "600" }, "'start'");
            await RejectAsync(new { variablesReference, count = 1.5 }, "'count'");
            await RejectAsync(new { variablesReference, filter = "all" }, "'filter'");
            await RejectAsync(new { variablesReference, filter = true }, "'filter'");

            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("stopped");
            await RejectAsync(new { variablesReference, filter = "indexed", start = 600, count = 2 }, "current debug state");
            await RejectAsync(new { variablesReference = nestedReference, filter = "named" }, "current debug state");

            async Task<JsonElement[]> ChildrenAsync(object args) =>
                (await request("variables", args)).GetProperty("body").GetProperty("variables").EnumerateArray().ToArray();

            async Task RejectAsync(object args, string error)
            {
                var invalid = await server.DebugRequestAsync("variables", args);
                Assert.False(invalid.GetProperty("success").GetBoolean(), invalid.GetRawText());
                Assert.False(invalid.TryGetProperty("body", out _), invalid.GetRawText());
                Assert.Contains(error, invalid.GetProperty("message").GetString());
            }
        }, new { supportsVariablePaging });
    }

    private static async Task<JsonElement[]> ArrayVariablesAsync(Func<string, object, Task<JsonElement>> request, int variablesReference) =>
        (await request("variables", new { variablesReference })).GetProperty("body").GetProperty("variables").EnumerateArray().ToArray();

    private static int VariableReference(JsonElement variable) => variable.GetProperty("variablesReference").GetInt32();

    private static void AssertVariable(JsonElement variable, string name, string value, int variablesReference, int? indexedVariables = null)
    {
        var expected = indexedVariables is { } count
            ? JsonSerializer.SerializeToElement(new { name, value, variablesReference, indexedVariables = count })
            : JsonSerializer.SerializeToElement(new { name, value, variablesReference });
        Assert.True(JsonElement.DeepEquals(expected, variable), variable.GetRawText());
    }
}
