using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task DocumentSymbolsKeepLegacyFlatShapeWithoutHierarchy(bool? hierarchy)
    {
        await using var server = new NativeServer();
        await InitializeOutlineAsync(server, hierarchy);
        const string uri = "untitled:FlatOutline";
        const string text = "class Count { [int] $Value; Count() {} }\nfunction Get-Count {}\nenum Mode { Ready = 3 }\n" +
            "#region Flat\n$flat = 1\n#endregion";
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });
        var symbols = await server.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri } });

        Assert.Collection(symbols.EnumerateArray(),
            symbol => CheckFlat(symbol, "Count", 12, Range(0, 28, 0, 38)),
            symbol => CheckFlat(symbol, "Get-Count", 12, Range(1, 0, 1, 21)),
            symbol => CheckFlat(symbol, "Count", 5, Range(0, 0, 0, 40)),
            symbol => CheckFlat(symbol, "Mode", 10, Range(2, 0, 2, 23)));
        await server.ShutdownAsync();

        static void CheckFlat(JsonElement symbol, string name, int kind, object range)
        {
            Assert.Equal(name, symbol.GetProperty("name").GetString());
            Assert.Equal(kind, symbol.GetProperty("kind").GetInt32());
            Assert.False(symbol.TryGetProperty("children", out _));
            Assert.False(symbol.TryGetProperty("selectionRange", out _));
            Assert.False(symbol.TryGetProperty("range", out _));
            var location = symbol.GetProperty("location");
            Assert.Equal(uri, location.GetProperty("uri").GetString());
            Assert.Equal(JsonSerializer.Serialize(range), location.GetProperty("range").GetRawText());
        }
    }

    [Fact]
    public async Task NegotiatedOutlineProjectsCurrentUtf8MemberRangesWithoutChangingWorkspaceSymbols()
    {
        await using var server = new NativeServer();
        await InitializeOutlineAsync(server, true, "utf-8");
        const string uri = "untitled:HierarchicalOutline";
        string[] lines =
        [
            "class Counter {",
            "    [Obsolete('😀')] hidden [int] $Value = 2",
            "    Counter() {}",
            "    [void] Read() {}",
            "    [void] Read([int] $n) {}",
            "}",
            "function Get-Counter {}",
            "enum State { Ready = 3; Busy }",
        ];
        var document = new { textDocument = new { uri } };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri, version = 1, text = string.Join("\r\n", lines) } });
        var symbols = await server.RequestAsync("textDocument/documentSymbol", document);
        Assert.Collection(symbols.EnumerateArray(),
            symbol => CheckSymbol(symbol, "Get-Counter", 12, Range(6, 0, 6, 23), Range(6, 9, 6, 20)),
            symbol =>
            {
                CheckSymbol(symbol, "Counter", 5, Range(0, 0, 5, 1), Range(0, 6, 0, 13));
                Assert.Collection(symbol.GetProperty("children").EnumerateArray(),
                    child => CheckSymbol(child, "Value", 7, Range(1, 4, 1, 46), Range(1, 36, 1, 42)),
                    child => CheckSymbol(child, "Counter", 9, Range(2, 4, 2, 16), Range(2, 4, 2, 11)),
                    child => CheckSymbol(child, "Read", 6, Range(3, 4, 3, 20), Range(3, 11, 3, 15)),
                    child => CheckSymbol(child, "Read", 6, Range(4, 4, 4, 28), Range(4, 11, 4, 15)));
            },
            symbol =>
            {
                CheckSymbol(symbol, "State", 10, Range(7, 0, 7, 30), Range(7, 5, 7, 10));
                Assert.Collection(symbol.GetProperty("children").EnumerateArray(),
                    child => CheckSymbol(child, "Ready", 22, Range(7, 13, 7, 23), Range(7, 13, 7, 18)),
                    child => CheckSymbol(child, "Busy", 22, Range(7, 24, 7, 28), Range(7, 24, 7, 28)));
            });
        Assert.Empty((await server.RequestAsync("workspace/symbol", new { query = "Value" })).EnumerateArray());
        var workspaceType = Assert.Single((await server.RequestAsync("workspace/symbol", new { query = "State" })).EnumerateArray());
        Assert.True(workspaceType.TryGetProperty("location", out _));
        Assert.False(workspaceType.TryGetProperty("children", out _));

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { range = Range(1, 36, 1, 42), text = "$Renamed" } },
        });
        var updated = (await server.RequestAsync("textDocument/documentSymbol", document))[1].GetProperty("children")[0];
        CheckSymbol(updated, "Renamed", 7, Range(1, 4, 1, 48), Range(1, 36, 1, 44));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task NegotiatedOutlineNestsFunctionsUnderTheirContainingFunctionOrMethod()
    {
        await using var server = new NativeServer();
        await InitializeOutlineAsync(server, true);
        const string uri = "untitled:NestedOutline";
        const string text = """
            class Container {
                [void] Invoke() {
                    function MethodInner {}
                }
            }
            function Outer {
                function Inner { function Leaf {} }
            }
            function After {}
            """;
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });
        var symbols = await server.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri } });

        Assert.Collection(symbols.EnumerateArray(),
            outer =>
            {
                CheckSymbol(outer, "Outer", 12, Range(5, 0, 7, 1), Range(5, 9, 5, 14));
                var inner = Assert.Single(outer.GetProperty("children").EnumerateArray());
                CheckSymbol(inner, "Inner", 12, Range(6, 4, 6, 39), Range(6, 13, 6, 18));
                var leaf = Assert.Single(inner.GetProperty("children").EnumerateArray());
                CheckSymbol(leaf, "Leaf", 12, Range(6, 21, 6, 37), Range(6, 30, 6, 34));
            },
            after => CheckSymbol(after, "After", 12, Range(8, 0, 8, 17), Range(8, 9, 8, 14)),
            type =>
            {
                CheckSymbol(type, "Container", 5, Range(0, 0, 4, 1), Range(0, 6, 0, 15));
                var method = Assert.Single(type.GetProperty("children").EnumerateArray());
                CheckSymbol(method, "Invoke", 6, Range(1, 4, 3, 5), Range(1, 11, 1, 17));
                var inner = Assert.Single(method.GetProperty("children").EnumerateArray());
                CheckSymbol(inner, "MethodInner", 12, Range(2, 8, 2, 31), Range(2, 17, 2, 28));
            });
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task NegotiatedOutlineNestsNamedRegionsFromTheUnsavedBuffer()
    {
        await using var server = new NativeServer();
        await InitializeOutlineAsync(server, true);
        const string uri = "untitled:RegionOutline";
        const string text = """
            #region Setup
            $config = 1
              #REGION Helpers
            function Get-Thing {}
            #endregion
            #endregion
            #region
            function Unnamed {}
            #endregion
            $text = @'
            #region NotARegion
            '@
            function Crossing {
            #region Crossing
            }
            #endregion
            Write-Output 1 #region Trailing
            #region Unclosed
            $config = 2
            """;
        var document = new { textDocument = new { uri } };
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });
        var symbols = await server.RequestAsync("textDocument/documentSymbol", document);

        Assert.Collection(symbols.EnumerateArray(),
            symbol => CheckSymbol(symbol, "Unnamed", 12, Range(7, 0, 7, 19), Range(7, 9, 7, 16)),
            symbol => CheckSymbol(symbol, "Crossing", 12, Range(12, 0, 14, 1), Range(12, 9, 12, 17)),
            symbol => CheckSymbol(symbol, "$text", 13, Range(9, 0, 11, 2), Range(9, 0, 9, 5)),
            setup =>
            {
                CheckSymbol(setup, "Setup", 3, Range(0, 0, 5, 10), Range(0, 0, 0, 13));
                Assert.Collection(setup.GetProperty("children").EnumerateArray(),
                    variable => CheckSymbol(variable, "$config", 13, Range(1, 0, 1, 11), Range(1, 0, 1, 7)),
                    helpers =>
                    {
                        CheckSymbol(helpers, "Helpers", 3, Range(2, 2, 4, 10), Range(2, 2, 2, 17));
                        var function = Assert.Single(helpers.GetProperty("children").EnumerateArray());
                        CheckSymbol(function, "Get-Thing", 12, Range(3, 0, 3, 21), Range(3, 9, 3, 18));
                    });
            });
        Assert.Empty((await server.RequestAsync("workspace/symbol", new { query = "Setup" })).EnumerateArray());
        Assert.Empty((await server.RequestAsync("workspace/symbol", new { query = "config" })).EnumerateArray());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { range = Range(6, 7, 6, 7), text = " Named" } },
        });
        symbols = await server.RequestAsync("textDocument/documentSymbol", document);
        var named = symbols.EnumerateArray().Single(symbol => symbol.GetProperty("name").GetString() == "Named");
        CheckSymbol(named, "Named", 3, Range(6, 0, 8, 10), Range(6, 0, 6, 13));
        CheckSymbol(Assert.Single(named.GetProperty("children").EnumerateArray()), "Unnamed", 12,
            Range(7, 0, 7, 19), Range(7, 9, 7, 16));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task NegotiatedOutlineListsFirstScriptScopeAssignments()
    {
        await using var server = new NativeServer();
        await InitializeOutlineAsync(server, true);
        const string uri = "untitled:VariableOutline";
        const string text = """
            param($Path)
            $Count = 0
            [int]$Typed, $Second = 1, 2
            $count = 5
            $null = Get-Item .
            $env:TEMP = 'x'
            $Other.Value = 1
            $script:Scoped = 1
            if ($true) { $Nested = 1 }
            function Set-It { $Local = 1 }
            """;
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });
        var symbols = await server.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri } });

        Assert.Collection(symbols.EnumerateArray(),
            symbol =>
            {
                CheckSymbol(symbol, "Set-It", 12, Range(9, 0, 9, 30), Range(9, 9, 9, 15));
                Assert.False(symbol.TryGetProperty("children", out _));
            },
            symbol => CheckSymbol(symbol, "$Count", 13, Range(1, 0, 1, 10), Range(1, 0, 1, 6)),
            symbol => CheckSymbol(symbol, "$Typed", 13, Range(2, 0, 2, 27), Range(2, 5, 2, 11)),
            symbol => CheckSymbol(symbol, "$Second", 13, Range(2, 0, 2, 27), Range(2, 13, 2, 20)),
            symbol => CheckSymbol(symbol, "$script:Scoped", 13, Range(7, 0, 7, 18), Range(7, 0, 7, 14)));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task NegotiatedOutlineListsDataFileKeys()
    {
        await using var server = new NativeServer();
        await InitializeOutlineAsync(server, true);
        const string uri = "untitled:Manifest.psd1";
        const string text = """
            @{
                RootModule = 'Sample.psm1'
                'Quoted Key' = 1
                PrivateData = @{
                    PSData = @{ Tags = @() }
                }
            }
            """;
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });
        var symbols = await server.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri } });

        Assert.Collection(symbols.EnumerateArray(),
            symbol => CheckSymbol(symbol, "RootModule", 20, Range(1, 4, 1, 30), Range(1, 4, 1, 14)),
            symbol => CheckSymbol(symbol, "Quoted Key", 20, Range(2, 4, 2, 20), Range(2, 4, 2, 16)),
            privateData =>
            {
                CheckSymbol(privateData, "PrivateData", 20, Range(3, 4, 5, 5), Range(3, 4, 3, 15));
                var psData = Assert.Single(privateData.GetProperty("children").EnumerateArray());
                CheckSymbol(psData, "PSData", 20, Range(4, 8, 4, 32), Range(4, 8, 4, 14));
                CheckSymbol(Assert.Single(psData.GetProperty("children").EnumerateArray()), "Tags", 20,
                    Range(4, 20, 4, 30), Range(4, 20, 4, 24));
            });
        Assert.Empty((await server.RequestAsync("workspace/symbol", new { query = "RootModule" })).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task DeeplyNestedFunctionsStayVisibleInTheOutline()
    {
        await using var server = new NativeServer();
        await InitializeOutlineAsync(server, true);
        const string uri = "untitled:DeepOutline";
        var names = Enumerable.Range(0, 48).Select(i => $"Level{i}").ToArray();
        string text = string.Concat(names.Select(name => $"function {name} {{\n")) + new string('}', names.Length);
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });
        var symbols = await server.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri } });

        var pending = new Stack<JsonElement>(symbols.EnumerateArray().Reverse());
        var actual = new List<string?>();
        while (pending.TryPop(out var symbol))
        {
            actual.Add(symbol.GetProperty("name").GetString());
            if (symbol.TryGetProperty("children", out var children))
                foreach (var child in children.EnumerateArray().Reverse())
                    pending.Push(child);
        }
        Assert.Equal(names, actual);
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task DeeplyNestedDataKeysStayVisibleInTheOutline()
    {
        await using var server = new NativeServer();
        await InitializeOutlineAsync(server, true);
        const string uri = "untitled:DeepManifest.psd1";
        var names = Enumerable.Range(0, 40).Select(i => $"Key{i}").ToArray();
        string text = "@{" + string.Concat(names.Select(name => $"{name}=@{{")) + new string('}', names.Length + 1);
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });
        var symbols = await server.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri } });

        var pending = new Stack<JsonElement>(symbols.EnumerateArray().Reverse());
        var actual = new List<string?>();
        while (pending.TryPop(out var symbol))
        {
            actual.Add(symbol.GetProperty("name").GetString());
            if (symbol.TryGetProperty("children", out var children))
                foreach (var child in children.EnumerateArray().Reverse())
                    pending.Push(child);
        }
        Assert.Equal(names, actual);
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task NamedRegionsEndingInsideADeclarationAreNotListed()
    {
        await using var server = new NativeServer();
        await InitializeOutlineAsync(server, true);
        const string uri = "untitled:CrossingRegions";
        const string text = """
            #region Before
            function Outer {
            #endregion
            }
            #region Around
            function Inner {}
            #endregion
            """;
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });
        var symbols = await server.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri } });

        Assert.Collection(symbols.EnumerateArray(),
            symbol => CheckSymbol(symbol, "Outer", 12, Range(1, 0, 3, 1), Range(1, 9, 1, 14)),
            around =>
            {
                CheckSymbol(around, "Around", 3, Range(4, 0, 6, 10), Range(4, 0, 4, 14));
                CheckSymbol(Assert.Single(around.GetProperty("children").EnumerateArray()), "Inner", 12,
                    Range(5, 0, 5, 17), Range(5, 9, 5, 14));
            });
        await server.ShutdownAsync();
    }

    private static async Task InitializeOutlineAsync(NativeServer server, bool? hierarchy, string encoding = "utf-16")
    {
        object textDocument = hierarchy.HasValue
            ? new { diagnostic = new { }, documentSymbol = new { hierarchicalDocumentSymbolSupport = hierarchy.Value } }
            : new { diagnostic = new { } };
        var result = await server.RequestAsync("initialize", new
        {
            capabilities = new { general = new { positionEncodings = new[] { encoding } }, textDocument },
        });
        var capabilities = result.GetProperty("capabilities");
        Assert.True(capabilities.GetProperty("documentSymbolProvider").GetBoolean());
        Assert.Equal(encoding, capabilities.GetProperty("positionEncoding").GetString());
        await server.SendAsync("initialized", null, new { });
    }

    private static void CheckSymbol(JsonElement symbol, string name, int kind, object range, object selectionRange)
    {
        Assert.Equal(name, symbol.GetProperty("name").GetString());
        Assert.Equal(kind, symbol.GetProperty("kind").GetInt32());
        Assert.False(symbol.TryGetProperty("location", out _));
        Assert.Equal(JsonSerializer.Serialize(range), symbol.GetProperty("range").GetRawText());
        Assert.Equal(JsonSerializer.Serialize(selectionRange), symbol.GetProperty("selectionRange").GetRawText());
    }
}
