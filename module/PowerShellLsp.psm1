Set-StrictMode -Version Latest

function Get-PowerShellLspAnalysis {
    param([Parameter(Mandatory)][AllowEmptyString()][string] $Text, [switch] $SymbolsOnly, [switch] $IncludeOutline, [switch] $IncludeLabels)

    $ast = $tokens = $errors = $null
    $deferred = [PowerShellLsp.Debugging.StaticPowerShellParser]::TryParse(
        $Text, [ref] $ast, [ref] $tokens, [ref] $errors)
    if ($null -ne $deferred) {
        return [PowerShellLsp.Worker.AnalysisResponse]::new(
            [PowerShellLsp.Worker.AnalysisProtocol]::Version, @($deferred), @(), @(), @(), @(), @(), $true,
            $null, $null, $null, $null)
    }
    if ($SymbolsOnly) {
        return [PowerShellLsp.Worker.AnalysisResponse]::new(
            [PowerShellLsp.Worker.AnalysisProtocol]::Version, @(),
            [PowerShellLsp.Debugging.StaticPowerShellSymbols]::GetFunctions($ast),
            @(), @(), @(), @(), $false, (Get-StaticTypeAnalysis -Ast $ast -Tokens $tokens -Text $Text -DefinitionsOnly),
            $null, $null, $null)
    }

    $functionAsts = $ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
    }, $true)
    $functions = @(foreach ($functionAst in $functionAsts) {
        if ($IncludeOutline) {
            [PowerShellLsp.Debugging.StaticPowerShellSymbols]::GetOutlineFunction($functionAst, $tokens)
        } else {
            [PowerShellLsp.Worker.FunctionSymbol]::new(
                $functionAst.Extent.StartOffset, $functionAst.Extent.EndOffset, $functionAst.Name)
        }
    })

    $diagnostics = @(foreach ($parseError in $errors) {
        [PowerShellLsp.Worker.ParseDiagnostic]::new(
            $parseError.Extent.StartOffset, $parseError.Extent.EndOffset, $parseError.ErrorId, $parseError.Message)
    })
    $folds = @(foreach ($block in $ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.StatementBlockAst] -or
            $node -is [System.Management.Automation.Language.ScriptBlockExpressionAst] -or
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
    }, $true)) {
        if ($block.Extent.EndLineNumber -gt $block.Extent.StartLineNumber) {
            [PowerShellLsp.Worker.Fold]::new($block.Extent.StartOffset, $block.Extent.EndOffset)
        }
    })
    $labelOffsets = $null
    if ($IncludeLabels) {
        $labelOffsets = [PowerShellLsp.Debugging.StaticPowerShellSymbols]::GetLabelOffsets($ast, $tokens)
    }
    $highlights = @(foreach ($token in $tokens) {
        $kind = switch ($token.Kind) {
            { $null -ne $labelOffsets -and $labelOffsets.Contains($token.Extent.StartOffset) } { 'Label'; break }
            'Comment' { 'Comment'; break }
            { $_ -in 'Variable', 'SplattedVariable' } { 'Variable'; break }
            { $_ -in 'StringLiteral', 'StringExpandable', 'HereStringLiteral', 'HereStringExpandable' } { 'String'; break }
            'Number' { 'Number'; break }
            default {
                if ($token.TokenFlags.HasFlag([System.Management.Automation.Language.TokenFlags]::Keyword)) { 'Keyword' }
                elseif ($token.TokenFlags.HasFlag([System.Management.Automation.Language.TokenFlags]::TypeName)) { 'Type' }
                elseif ($token.TokenFlags.HasFlag([System.Management.Automation.Language.TokenFlags]::CommandName)) { 'Function' }
                elseif (($token.TokenFlags -band (
                    [System.Management.Automation.Language.TokenFlags]::BinaryOperator -bor
                    [System.Management.Automation.Language.TokenFlags]::AssignmentOperator -bor
                    [System.Management.Automation.Language.TokenFlags]::UnaryOperator))) { 'Operator' }
            }
        }
        if ($null -ne $kind) {
            [PowerShellLsp.Worker.Highlight]::new(
                $token.Extent.StartOffset, $token.Extent.EndOffset, [PowerShellLsp.Worker.HighlightKind] $kind)
        }
    })
    $occurrences = [PowerShellLsp.Worker.FunctionOccurrence[]] @()
    $hasDynamicInvocation = $ast.UsingStatements.Count -gt 0
    $links = [PowerShellLsp.Worker.FileLink[]] @(Get-StaticFileLinks -Ast $ast -Text $Text)
    $staticImports = $null
    foreach ($link in $links) {
        if ($null -ne $link.DotSourceStart) {
            if ($null -eq $staticImports) { $staticImports = [Collections.Generic.HashSet[int]]::new() }
            $null = $staticImports.Add($link.DotSourceStart)
        }
    }
    $externalCalls = if ($null -ne $staticImports -and -not $hasDynamicInvocation) {
        , [Collections.Generic.List[PowerShellLsp.Worker.CommandReference]]::new()
    }
    $checkScriptParameters = $null -ne $ast.ParamBlock -and $ast.ParamBlock.Parameters.Count -gt 0 -and
        $null -eq $ast.DynamicParamBlock -and $errors.Length -eq 0 -and -not $hasDynamicInvocation
    $functionCalls = $null
    if ($functionAsts.Count -gt 0 -or $null -ne $externalCalls -or $checkScriptParameters) {
        $occurrences = [PowerShellLsp.Worker.FunctionOccurrence[]] @(Get-StaticFunctionOccurrences -Ast $ast -Functions $functionAsts -Tokens $tokens `
            -HasDynamicInvocation ([ref] $hasDynamicInvocation) -StaticImports $staticImports `
            -ExternalCalls ([ref] $externalCalls) -FunctionCalls ([ref] $functionCalls) -CheckScriptParameters:$checkScriptParameters)
    }
    $parameterVariableUses = $null
    if ($errors.Length -eq 0 -and -not $hasDynamicInvocation -and ($occurrences.Length -gt 0 -or $checkScriptParameters)) {
        $parameterVariableUses = [PowerShellLsp.Debugging.StaticPowerShellSymbols]::GetParameterVariableUses($ast, $Text, $occurrences)
    }

    return [PowerShellLsp.Worker.AnalysisResponse]::new(
        [PowerShellLsp.Worker.AnalysisProtocol]::Version,
        [PowerShellLsp.Worker.ParseDiagnostic[]] $diagnostics,
        [PowerShellLsp.Worker.FunctionSymbol[]] $functions,
        [PowerShellLsp.Worker.Fold[]] $folds,
        [PowerShellLsp.Worker.Highlight[]] $highlights,
        $occurrences,
        $links,
        $hasDynamicInvocation,
        (Get-StaticTypeAnalysis -Ast $ast -Tokens $tokens -Text $Text -IncludeOutline:$IncludeOutline),
        $(if ($null -ne $externalCalls) { , $externalCalls.ToArray() }),
        $(if ($null -ne $functionCalls) { , $functionCalls.ToArray() }),
        $parameterVariableUses)
}

function Get-StaticTypeAnalysis {
    param($Ast, $Tokens, [string] $Text, [switch] $DefinitionsOnly, [switch] $IncludeOutline)

    if ($Text.IndexOf('class', [StringComparison]::OrdinalIgnoreCase) -lt 0 -and
        $Text.IndexOf('enum', [StringComparison]::OrdinalIgnoreCase) -lt 0) { return }

    $nodes = $Ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.TypeDefinitionAst] -or
            (-not $DefinitionsOnly -and ($node -is [System.Management.Automation.Language.TypeExpressionAst] -or
                $node -is [System.Management.Automation.Language.TypeConstraintAst]))
    }, $true)
    $definitionAsts = if ($DefinitionsOnly) { $nodes } else {
        $nodes.Where({ $_ -is [System.Management.Automation.Language.TypeDefinitionAst] })
    }
    $nameCounts = [Collections.Generic.Dictionary[string, int]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($definition in $definitionAsts) {
        $count = 0
        $null = $nameCounts.TryGetValue($definition.Name, [ref] $count)
        $nameCounts[$definition.Name] = $count + 1
    }

    $declared = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $index = 0
    $definitions = @(foreach ($definition in $definitionAsts) {
        if ($definition.Parent -ne $Ast.EndBlock -or -not $Ast.EndBlock.Unnamed -or
            $nameCounts[$definition.Name] -ne 1) { continue }
        $afterAttributes = $definition.Extent.StartOffset
        if ($definition.Attributes.Count -gt 0) {
            $afterAttributes = $definition.Attributes[-1].Extent.EndOffset
        }
        $keyword = if ($definition.IsEnum) { 'Enum' } else { 'Class' }
        while ($index -lt $Tokens.Length -and $Tokens[$index].Extent.StartOffset -lt $definition.Extent.EndOffset -and
            ($Tokens[$index].Extent.StartOffset -lt $afterAttributes -or $Tokens[$index].Kind -ne $keyword)) {
            $index++
        }
        if ($index + 1 -ge $Tokens.Length -or $Tokens[$index].Extent.StartOffset -ge $definition.Extent.EndOffset) { continue }
        $nameToken = $Tokens[$index + 1]
        if ($nameToken.Text -ine $definition.Name) { continue }

        $base = if ($definition.IsClass -and $definition.BaseTypes.Count -gt 0 -and
            $definition.BaseTypes[0].TypeName -is [System.Management.Automation.Language.TypeName]) {
            $definition.BaseTypes[0].TypeName.FullName
        }
        $null = $declared.Add($definition.Name)
        $members = if ($IncludeOutline) {
            , [PowerShellLsp.Debugging.StaticPowerShellSymbols]::GetTypeMembers($definition, $Tokens)
        }
        [PowerShellLsp.Worker.TypeSymbol]::new(
            $definition.Extent.StartOffset, $definition.Extent.EndOffset, $nameToken.Extent.StartOffset,
            $nameToken.Extent.EndOffset, $definition.Name, $definition.IsEnum, $base, $members)
    })
    if ($declared.Count -eq 0) { return }
    if ($DefinitionsOnly) {
        return [PowerShellLsp.Worker.TypeAnalysis]::new($definitions, @())
    }

    $references = @(foreach ($node in $nodes) {
        if ($node -is [System.Management.Automation.Language.TypeDefinitionAst]) { continue }
        $name = $node.TypeName
        if ($name -is [System.Management.Automation.Language.TypeName] -and $declared.Contains($name.FullName)) {
            [PowerShellLsp.Worker.TypeReference]::new($name.Extent.StartOffset, $name.Extent.EndOffset, $name.FullName)
        }
    })
    return [PowerShellLsp.Worker.TypeAnalysis]::new($definitions, $references)
}

function Get-StaticFileLinks {
    param($Ast, [string] $Text)

    if ($Text.IndexOf('PSScriptRoot', [StringComparison]::OrdinalIgnoreCase) -lt 0) { return }
    foreach ($command in $Ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and $node.InvocationOperator -in 'Dot', 'Ampersand'
    }, $true)) {
        $argument = $command.CommandElements[0]
        if ($argument -isnot [System.Management.Automation.Language.ExpandableStringExpressionAst] -or
            $argument.NestedExpressions.Count -ne 1) { continue }
        $variable = $argument.NestedExpressions[0]
        if ($variable -isnot [System.Management.Automation.Language.VariableExpressionAst] -or
            $variable.VariablePath.UserPath -ne 'PSScriptRoot' -or
            -not $argument.Value.StartsWith($variable.Extent.Text, [StringComparison]::OrdinalIgnoreCase)) { continue }

        $suffix = $argument.Value.Substring($variable.Extent.Text.Length)
        if ($suffix -match '^[\\/][^*?]+\.ps1$') {
            $dotSource = if ($command.InvocationOperator -eq 'Dot' -and $command.CommandElements.Count -eq 1 -and
                (Test-DirectScriptCommand -Command $command -Ast $Ast)) { $command.Extent.StartOffset }
            [PowerShellLsp.Worker.FileLink]::new($argument.Extent.StartOffset, $argument.Extent.EndOffset, ".$suffix", $dotSource)
        }
    }
}

function Test-DirectScriptCommand {
    param($Command, $Ast)

    return $Command.Redirections.Count -eq 0 -and
        $Command.Parent -is [System.Management.Automation.Language.PipelineAst] -and
        $Command.Parent.PipelineElements.Count -eq 1 -and
        $Command.Parent.Parent -eq $Ast.EndBlock -and $Ast.EndBlock.Unnamed
}

function Get-StaticFunctionOccurrences {
    param($Ast, $Functions, $Tokens, [ref] $HasDynamicInvocation, $StaticImports, [ref] $ExternalCalls, [ref] $FunctionCalls,
        [switch] $CheckScriptParameters)

    $tokensByOffset = [Collections.Generic.Dictionary[int, int]]::new()
    if ($Functions.Count -gt 0) {
        for ($i = 0; $i -lt $Tokens.Length; $i++) {
            $tokensByOffset[$Tokens[$i].Extent.StartOffset] = $i
        }
    }
    $nameCounts = [Collections.Generic.Dictionary[string, int]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($functionAst in $Functions) {
        $name = $functionAst.Name -replace '^(?:global|local|private|script):', ''
        $count = 0
        $null = $nameCounts.TryGetValue($name, [ref] $count)
        $nameCounts[$name] = $count + 1
    }
    $declared = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $positionalParameters = [Collections.Generic.Dictionary[string, string[]]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($functionAst in $Functions) {
        $keywordIndex = 0
        if ($functionAst.Parent -isnot [System.Management.Automation.Language.NamedBlockAst] -or
            $functionAst.Parent.Parent -ne $Ast -or $functionAst.Name -match '[:\\/]' -or
            $nameCounts[$functionAst.Name] -ne 1 -or
            -not $tokensByOffset.TryGetValue($functionAst.Extent.StartOffset, [ref] $keywordIndex) -or
            $keywordIndex + 1 -ge $Tokens.Length) {
            continue
        }

        $nameToken = $Tokens[$keywordIndex + 1]
        if ($nameToken.Text -ine $functionAst.Name) {
            continue
        }
        $null = $declared.Add($functionAst.Name)
        $parameters = $functionAst.Parameters
        if ($null -ne $functionAst.Body.ParamBlock) {
            $parameters = $functionAst.Body.ParamBlock.Parameters
        }
        $names = [string[]] @(foreach ($parameter in $parameters) { $parameter.Name.VariablePath.UserPath })
        $parameterExtents = $null
        if ($names.Length -gt 0 -and $null -eq $functionAst.Body.DynamicParamBlock) {
            # Keep extents in signature order without sending the names a second time.
            $parameterExtents = [PowerShellLsp.Worker.ParameterExtent[]] @(foreach ($parameter in $parameters) {
                [PowerShellLsp.Worker.ParameterExtent]::new(
                    $parameter.Name.Extent.StartOffset, $parameter.Name.Extent.EndOffset)
            })
            if (($null -eq $functionAst.Body.ParamBlock -or $functionAst.Body.ParamBlock.Attributes.Count -eq 0) -and
                $parameters.Where({ $_.Attributes.Count -gt 0 }).Count -eq 0) {
                $positionalParameters[$functionAst.Name] = $names
            }
        }
        [PowerShellLsp.Worker.FunctionOccurrence]::new(
            $nameToken.Extent.StartOffset, $nameToken.Extent.EndOffset, $functionAst.Name, $true,
            $names, $null, $null, $parameterExtents, $false)
    }
    if ($declared.Count -eq 0 -and $null -eq $ExternalCalls.Value -and -not $CheckScriptParameters) { return }

    foreach ($command in $Ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst]
    }, $true)) {
        $commandName = $command.GetCommandName()
        if ((-not $HasDynamicInvocation.Value -or $null -ne $ExternalCalls.Value) -and
            ($command.InvocationOperator -in 'Ampersand', 'Dot' -or
                $commandName -match '(?:^|\\)(Invoke-Expression|iex|Import-Module|ipmo|New-Alias|nal|Set-Alias|sal)$')) {
            $HasDynamicInvocation.Value = $true
            if ($null -ne $ExternalCalls.Value -and -not $StaticImports.Contains($command.Extent.StartOffset)) {
                $ExternalCalls.Value = $null
            }
        }
        if ($command.InvocationOperator -ne [System.Management.Automation.Language.TokenKind]::Unknown -or
            $command.CommandElements[0] -isnot [System.Management.Automation.Language.StringConstantExpressionAst] -or
            $command.CommandElements[0].StringConstantType -ne [System.Management.Automation.Language.StringConstantType]::BareWord) {
            continue
        }
        $extent = $command.CommandElements[0].Extent
        if (-not $declared.Contains($commandName)) {
            if ($null -ne $ExternalCalls.Value -and -not $nameCounts.ContainsKey($commandName) -and
                (Test-DirectScriptCommand -Command $command -Ast $Ast)) {
                $ExternalCalls.Value.Add([PowerShellLsp.Worker.CommandReference]::new(
                    $extent.StartOffset, $extent.EndOffset, $commandName))
            }
            continue
        }

        $scope = $command.Parent
        while ($null -ne $scope -and $scope -isnot [System.Management.Automation.Language.ScriptBlockAst]) {
            $scope = $scope.Parent
        }
        if ($scope -eq $Ast) {
            $hasSplat = $false
            $arguments = @(foreach ($element in $command.CommandElements) {
                if ($element -is [System.Management.Automation.Language.CommandParameterAst]) {
                    $start = $element.Extent.StartOffset
                    [PowerShellLsp.Worker.NamedArgument]::new($start, $start + 1 + $element.ParameterName.Length, $element.ParameterName)
                } elseif ($element -is [System.Management.Automation.Language.VariableExpressionAst] -and $element.Splatted) {
                    $hasSplat = $true
                }
            })
            $slots = $null
            $positional = if ($arguments.Count -eq 0 -and $positionalParameters.TryGetValue($commandName, [ref] $slots)) {
                @(Get-StaticPositionalHints -Command $command -Names $slots)
            }
            [PowerShellLsp.Worker.FunctionOccurrence]::new(
                $extent.StartOffset, $extent.EndOffset, $commandName, $false,
                $null, [PowerShellLsp.Worker.NamedArgument[]] $arguments, [PowerShellLsp.Worker.PositionalHint[]] $positional,
                $null, $hasSplat)
        } elseif ($null -ne $scope -and $scope.Parent -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $declared.Contains($scope.Parent.Name)) {
            if ($null -eq $FunctionCalls.Value) {
                $FunctionCalls.Value = [Collections.Generic.List[PowerShellLsp.Worker.FunctionCall]]::new()
            }
            $FunctionCalls.Value.Add([PowerShellLsp.Worker.FunctionCall]::new(
                $extent.StartOffset, $extent.EndOffset, $scope.Parent.Name, $commandName))
        }
    }
}

function Get-StaticPositionalHints {
    param($Command, [string[]] $Names)

    $elements = $Command.CommandElements
    if ($elements.Count -lt 2 -or $elements.Count -gt ($Names.Length + 1) -or $Command.Redirections.Count -gt 0 -or
        $Command.Parent -isnot [System.Management.Automation.Language.PipelineAst] -or
        $Command.Parent.PipelineElements.Count -ne 1) { return }

    for ($i = 1; $i -lt $elements.Count; $i++) {
        if ($elements[$i] -isnot [System.Management.Automation.Language.ConstantExpressionAst] -or
            $elements[$i].Extent.Text.StartsWith('-')) { return }
    }
    for ($i = 1; $i -lt $elements.Count; $i++) {
        $extent = $elements[$i].Extent
        [PowerShellLsp.Worker.PositionalHint]::new($extent.StartOffset, $Names[$i - 1], $extent.EndOffset, $i - 1)
    }
}

function Import-PowerShellLspWorkerLibraries {
    foreach ($library in Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'lib') -Filter '*.dll' -File) {
        Add-Type -LiteralPath $library.FullName
    }
}

function Start-PowerShellLspDebugWorker {
    Import-PowerShellLspWorkerLibraries

    $inputStream = [Console]::OpenStandardInput()
    $outputStream = [Console]::OpenStandardOutput()
    [Console]::SetOut([Console]::Error)
    [PowerShellLsp.Debugging.DebugSession]::Run($inputStream, $outputStream, $Host)
}

function Start-PowerShellLspCompletionWorker {
    Import-PowerShellLspWorkerLibraries

    $inputStream = [Console]::OpenStandardInput()
    $outputStream = [Console]::OpenStandardOutput()
    [Console]::SetOut([Console]::Error)
    [PowerShellLsp.Debugging.PowerShellCompletion]::Run($inputStream, $outputStream)
}

function Start-PowerShellLspTerminalSession {
    $pipeName = $env:POWERSHELL_LSP_SESSION_PIPE
    $secret = $env:POWERSHELL_LSP_SESSION_SECRET
    $editorPipe = $env:POWERSHELL_LSP_EDITOR_PIPE
    $editorToken = $env:POWERSHELL_LSP_EDITOR_TOKEN
    [Environment]::SetEnvironmentVariable('POWERSHELL_LSP_SESSION_PIPE', [NullString]::Value)
    [Environment]::SetEnvironmentVariable('POWERSHELL_LSP_SESSION_SECRET', [NullString]::Value)
    [Environment]::SetEnvironmentVariable('POWERSHELL_LSP_EDITOR_PIPE', [NullString]::Value)
    [Environment]::SetEnvironmentVariable('POWERSHELL_LSP_EDITOR_TOKEN', [NullString]::Value)

    Import-PowerShellLspWorkerLibraries
    [PowerShellLsp.Debugging.TerminalCompletionSession]::Start($pipeName, $secret)
    if ($editorPipe -and $editorToken) {
        $script:terminalEditor = [PowerShellLsp.Worker.TerminalEditorClient]::new($editorPipe, $editorToken)
        $workspace = [pscustomobject] @{}
        Add-Member -InputObject $workspace -Name OpenFile -MemberType ScriptMethod -Value {
            param([string] $path)

            if ([string]::IsNullOrEmpty($path)) { throw 'OpenFile requires a local filesystem path.' }
            $provider = $drive = $null
            try {
                $literalPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath(
                    $path, [ref] $provider, [ref] $drive)
            } catch {
                throw "OpenFile could not resolve '$path' as a local filesystem path: $($_.Exception.Message)"
            }
            if ($provider.Name -ne 'FileSystem') { throw 'OpenFile requires a local filesystem path.' }
            $script:terminalEditor.OpenFile($literalPath)
        }
        $global:psEditor = [pscustomobject] @{ Workspace = $workspace }
    }
    $null = Register-EngineEvent -SourceIdentifier PowerShell.OnIdle -Action {
        [PowerShellLsp.Debugging.TerminalCompletionSession]::CompleteOnIdle()
    }
    $null = Register-EngineEvent -SourceIdentifier PowerShell.Exiting -Action {
        [PowerShellLsp.Debugging.TerminalCompletionSession]::Stop()
    }
}

Export-ModuleMember -Function Get-PowerShellLspAnalysis, Start-PowerShellLspDebugWorker, Start-PowerShellLspCompletionWorker, Start-PowerShellLspTerminalSession
