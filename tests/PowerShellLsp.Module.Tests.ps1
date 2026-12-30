BeforeAll {
    $module = if ($env:POW_TEST_SERVER) {
        Join-Path (Split-Path -Parent $env:POW_TEST_SERVER) 'module'
    } else {
        Join-Path $PSScriptRoot '../artifacts/server/module'
    }
    Import-Module (Join-Path $module 'Pow.psd1') -ErrorAction Stop
    Add-Type -Path (Join-Path $module 'lib/WorkerProtocol.dll')
}

Describe 'PowerShell module' {
    It 'exports binary cmdlets' {
        $commands = Get-Command Get-PowAnalysis, Start-StaticWorker, Start-DebugWorker,
            Start-CompletionWorker, Start-TerminalSession

        $commands.CommandType | Should -Be @('Cmdlet', 'Cmdlet', 'Cmdlet', 'Cmdlet', 'Cmdlet')
        $commands.Source | Select-Object -Unique | Should -Be 'Pow'
    }
}

Describe 'PowerShell terminal completion session' {
    It 'quietly survives completion clients that disconnect early' {
        $name = 'pow-' + [guid]::NewGuid().ToString('N')
        $secret = [guid]::NewGuid().ToString('N')
        $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
        $command = @'
Add-Type -TypeDefinition 'public static class TerminalTestBlock {
    public static void Wait() {
        System.Console.WriteLine("ready");
        System.Console.ReadLine();
    }
}'
Import-Module $env:POW_TEST_MODULE
function Get-PowCachedSample {}
$PowCachedValue = 1
(Get-Variable PowCachedValue).Description = 'A cached value'
Set-Alias powsample Get-PowCachedSample -Description 'A cached alias'
Add-Type -TypeDefinition @"
using System.Collections;
using System.Collections.Generic;
using System.Management.Automation;
using System.Management.Automation.Language;
public class PowTestCompleter : IArgumentCompleter {
    public IEnumerable<CompletionResult> CompleteArgument(string command, string parameter, string word, CommandAst ast, IDictionary bound) {
        yield return new CompletionResult(word + "-from-" + bound["Color"] + (bound.Contains("All") ? "-all" : ""));
    }
}
public class PowHungCompleter : IArgumentCompleter {
    public IEnumerable<CompletionResult> CompleteArgument(string command, string parameter, string word, CommandAst ast, IDictionary bound) {
        System.Threading.Thread.Sleep(30000);
        return null;
    }
}
public class PowBlockingAttribute : System.Attribute {
    public PowBlockingAttribute() { System.Threading.Thread.Sleep(30000); }
}
public class PowTestGenerator : IValidateSetValuesGenerator {
    public string[] GetValidValues() { return new[] { "generated" }; }
}
"@
class PowClassCompleter : System.Management.Automation.IArgumentCompleter {
    [System.Collections.Generic.IEnumerable[System.Management.Automation.CompletionResult]] CompleteArgument(
        [string] $command, [string] $parameter, [string] $word, [System.Management.Automation.Language.CommandAst] $ast,
        [System.Collections.IDictionary] $bound) { return $null }
}
function Get-PowArgument {
    param(
        [Parameter()][ValidateSet('red', 'dark red')] $Color,
        [DayOfWeek] $Day,
        [ArgumentCompleter([PowTestCompleter])] $Compiled,
        [ArgumentCompletions('alpha', 'beta')] $Text,
        [ValidateSet([PowTestGenerator])] $Generated,
        [ArgumentCompleter({ 'script' })] $Script,
        [ArgumentCompletions('unused')] $Registered,
        [ArgumentCompleter([PowClassCompleter])] $Class,
        [PowBlocking()] $Unrelated,
        [switch] $All)
}
function Get-PowHung { param([ArgumentCompleter([PowHungCompleter])] $Value) }
Set-Alias powarg Get-PowArgument
Register-ArgumentCompleter -CommandName Get-PowArgument -ParameterName Registered -ScriptBlock { 'registered' }
Register-ArgumentCompleter -Native -CommandName pownative -ScriptBlock { 'native' }
Start-TerminalSession
[TerminalTestBlock]::Wait()
'@
        foreach ($argument in '-NoProfile', '-Command', $command) {
            $start.ArgumentList.Add($argument)
        }
        $start.Environment['POW_TEST_MODULE'] = Join-Path $module 'Pow.psd1'
        $start.Environment['POW_SESSION_PIPE'] = $name
        $start.Environment['POW_SESSION_SECRET'] = $secret
        $start.RedirectStandardInput = $true
        $start.RedirectStandardError = $true
        $start.RedirectStandardOutput = $true
        $session = [Diagnostics.Process]::Start($start)
        $none = [Threading.CancellationToken]::None
        $version = [PowerShellLsp.Worker.CompletionProtocol]::Version
        # The next client is only served promptly if this disconnected request is dropped.
        $abandoned = [PowerShellLsp.Worker.CompletionRequest]::new($version, $secret, 'Get-ChildItem -Pa', 17, $null, 30000)
        $request = [PowerShellLsp.Worker.CompletionRequest]::new($version, $secret, 'Get-ChildItem -Pa', 17, $null, 600)
        function Connect([int] $Timeout = 3000) {
            $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $name, 'InOut', 'Asynchronous')
            $pipe.Connect($Timeout)
            $pipe
        }
        function Receive($Pipe) {
            [PowerShellLsp.Worker.CompletionProtocol]::ReceiveReplyAsync($Pipe, $none).GetAwaiter().GetResult()
        }
        function Complete([string] $Text) {
            $pipe = Connect
            $cached = [PowerShellLsp.Worker.CompletionRequest]::new($version, $secret, $Text, $Text.Length, $null, 600)
            $null = [PowerShellLsp.Worker.CompletionProtocol]::SendAsync($pipe, $cached, $none).GetAwaiter().GetResult()
            Receive $pipe
            $pipe.Dispose()
        }
        try {
            $session.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(20)).GetAwaiter().GetResult() | Should -Be 'ready'
            # The first connection also waits for pwsh to start, which can exceed 3 seconds on busy Windows runners.
            (Connect 20000).Dispose()
            $pipe = Connect
            [PowerShellLsp.Worker.CompletionProtocol]::SendAsync($pipe, $abandoned, $none).GetAwaiter().GetResult()
            $pipe.Dispose()

            $pipe = Connect
            $elapsed = [Diagnostics.Stopwatch]::StartNew()
            [PowerShellLsp.Worker.CompletionProtocol]::SendAsync($pipe, $request, $none).GetAwaiter().GetResult()
            $reply = Receive $pipe
            $reply.Status | Should -Be ([PowerShellLsp.Worker.CompletionStatus]::Invoking)
            $reply.Purpose | Should -Be 'parameter completion'
            $reply = Receive $pipe
            $elapsed.Stop()
            $pipe.Dispose()
            $reply.Status | Should -Be ([PowerShellLsp.Worker.CompletionStatus]::Busy)
            $elapsed.ElapsedMilliseconds | Should -BeGreaterOrEqual 500
            $elapsed.ElapsedMilliseconds | Should -BeLessThan 2000

            # The session is still blocked, so these can only come from the cache.
            foreach ($case in @(
                    @{ Text = 'Get-PowCach'; Expected = 'Get-PowCachedSample' }
                    @{ Text = 'Import-Modu'; Expected = 'Import-Module' }
                    @{ Text = 'Add-Ty'; Expected = 'Add-Type' }
                    @{ Text = '"a $PowCach'; Expected = '$PowCachedValue' }
                    @{ Text = '$global:PowCach'; Expected = '$global:PowCachedValue' }
                    @{ Text = "`$PowLocal = 1`n`$PowLoc"; Expected = '$PowLocal' }
                    @{ Text = '$env:PAT'; Expected = '$env:PATH' }
                )) {
                $cached = Complete $case.Text
                $cached.Status | Should -Be ([PowerShellLsp.Worker.CompletionStatus]::Ok) -Because $case.Text
                $cached.Choices.Text | Should -Contain $case.Expected
                $cached.Start + $cached.Length | Should -Be $case.Text.Length
            }
            (Complete '$PowCach').Choices.Description | Should -Be 'A cached value'
            $variables = (Complete "`$powcachedvalue = 2`n`$PowCachedLocal = 3`n`$PowCach").Choices
            $variables.Text -join ' ' | Should -BeExactly '$PowCachedLocal $powcachedvalue'
            $variables.IsDocumentVariable | Should -Be @($true, $true)
            $variables | Where-Object Description | Should -BeNullOrEmpty
            $unrelated = (Complete 'function Other { $PowCachedValue = 2 }; $PowCach').Choices
            $unrelated.Text | Should -Be '$PowCachedValue'
            $unrelated.IsDocumentVariable | Should -BeFalse
            $unrelated.Description | Should -Be 'A cached value'
            $nested = (Complete 'function Other($PowParam) { $PowPar').Choices
            $nested.Text | Should -Be '$PowParam'
            $nested.IsDocumentVariable | Should -BeTrue
            $qualified = (Complete '$global:PowDocumentGlobal = 1; $global:PowDocumentG').Choices
            $qualified.Text | Should -Be '$global:PowDocumentGlobal'
            $qualified.IsDocumentVariable | Should -BeTrue
            foreach ($case in @(
                    @{ Text = '. { . { $PowDotSourceValue = 1 } }; $PowDotSour'; Expected = '$PowDotSourceValue' }
                    @{ Text = '$private:PowDotSourceValue = 1; . { $PowDotSour'; Expected = '$PowDotSourceValue' }
                    @{ Text = '. { $PowCachedValue = 2 }; $PowCach'; Expected = '$PowCachedValue' }
                )) {
                $dotSourced = Complete $case.Text
                $dotSourced.Status | Should -Be ([PowerShellLsp.Worker.CompletionStatus]::Ok) -Because $case.Text
                $dotSourced.Choices.Text | Should -Be $case.Expected
                $dotSourced.Choices.IsDocumentVariable | Should -BeTrue
                $dotSourced.Choices | Where-Object Description | Should -BeNullOrEmpty
            }
            $childScope = (Complete '& { $PowCachedValue = 2 }; $PowCach').Choices
            $childScope.IsDocumentVariable | Should -BeFalse
            $childScope.Description | Should -Be 'A cached value'
            foreach ($case in @(
                    @{ Text = 'Get-PowArgument -Color '; Expected = "red 'dark red'" }
                    @{ Text = 'Get-PowArgument -Col:d'; Expected = "'dark red'" }
                    @{ Text = 'Get-PowArgument r'; Expected = 'red' }
                    @{ Text = 'powarg -Color red Mon'; Expected = 'Monday' }
                    @{ Text = 'powarg -Color red -Compiled x'; Expected = 'x-from-red' }
                    @{ Text = 'powarg -All -Color red -Compiled x'; Expected = 'x-from-red-all' }
                    @{ Text = 'powarg -Text a'; Expected = 'alpha' }
                    @{ Text = 'powarg -Generated '; Expected = 'generated' }
                    @{ Text = 'powarg -ErrorAction Sil'; Expected = 'SilentlyContinue' }
                    @{ Text = 'Get-Date -DisplayHint DateT'; Expected = 'DateTime' }
                )) {
                $cached = Complete $case.Text
                $cached.Status | Should -Be ([PowerShellLsp.Worker.CompletionStatus]::Ok) -Because $case.Text
                $cached.Choices.Text -join ' ' | Should -Be $case.Expected -Because $case.Text
                $cached.Start + $cached.Length | Should -Be $case.Text.Length -Because $case.Text
            }
            foreach ($case in @(
                    @{ Text = 'powarg -Script '; Purpose = 'argument, path, or type completion' }
                    @{ Text = 'powarg -Class '; Purpose = 'argument, path, or type completion' }
                    @{ Text = 'powarg -Registered '; Purpose = 'argument completion (registered script completer)' }
                    @{ Text = 'pownative '; Purpose = 'native argument completion (registered script completer)' }
                    @{ Text = 'powarg -Color zzz'; Purpose = 'argument, path, or type completion' }
                    @{ Text = 'powarg -Color $PowCachedValue -Compiled x'; Purpose = 'argument, path, or type completion' }
                    @{ Text = 'function Get-PowArgument {}; Get-PowArgument -Color '; Purpose = 'argument, path, or type completion' }
                )) {
                (Complete $case.Text).Purpose | Should -Be $case.Purpose -Because $case.Text
            }
            # A hung completer is attempted once, never also sent to the session, and does not stop the listener.
            foreach ($attempt in 1..2) {
                $hung = Complete 'Get-PowHung -Value '
                $hung.Status | Should -Be ([PowerShellLsp.Worker.CompletionStatus]::Ok)
                $hung.Choices | Should -BeNullOrEmpty
            }
            (Complete 'powarg -Day Mon').Choices.Text | Should -Be 'Monday'
            (Complete 'powsamp').Choices.Description | Should -Be 'A cached alias'
            function Hover([string] $Text, [int] $Offset, [PowerShellLsp.Worker.CompletionRequestKind] $Kind = 'Hover') {
                $pipe = Connect
                $hover = [PowerShellLsp.Worker.CompletionRequest]::new($version, $secret, $Text, $Offset, $null, 600, $Kind)
                $null = [PowerShellLsp.Worker.CompletionProtocol]::SendAsync($pipe, $hover, $none).GetAwaiter().GetResult()
                Receive $pipe
                $pipe.Dispose()
            }
            $hover = Hover 'powsample; "a $global:PowCachedValue"' 25
            $hover.Choices.Description | Should -Be 'A cached value'
            $hover.Start | Should -Be 14
            $hover.Length | Should -Be 22
            (Hover 'powsample' 2).Choices.Description | Should -Be 'A cached alias'
            $shadowed = '$PowCachedValue; function Invoke-Example($PowCachedValue) { $PowCachedValue }'
            (Hover $shadowed 2).Choices.Description | Should -Be 'A cached value'
            (Hover $shadowed ($shadowed.Length - 4)).Choices | Should -BeNullOrEmpty
            (Hover 'param($PowCachedValue) $PowCachedValue' 25).Choices | Should -BeNullOrEmpty
            (Hover 'Get-PowUnknown' 2).Status | Should -Be ([PowerShellLsp.Worker.CompletionStatus]::Ok)
            # Command help for a cached command is answered while the session is busy, through aliases.
            $text = 'powarg -Color red -Day '
            $help = Hover $text $text.Length Command
            $help.Status | Should -Be ([PowerShellLsp.Worker.CompletionStatus]::Ok)
            $help.Start, $help.Length | Should -Be 0, 6
            $help.Command.Name | Should -Be 'Get-PowArgument'
            $help.Command.CommonParameters | Should -BeTrue
            $help.Command.Bound | Should -Be 'Color', 'Day'
            $help.Command.Active | Should -Be 'Day'
            $help.Command.ParameterSets | Should -HaveCount 1
            $set = $help.Command.ParameterSets[0]
            $set.IsDefault | Should -BeTrue
            $set.Parameters[0].Name, $set.Parameters[0].Position | Should -Be 'Color', 0
            ($set.Parameters | Where-Object Name -EQ All).Type | Should -Be 'switch'
            (Hover 'Get-PowArgument' 2).Command.Name | Should -Be 'Get-PowArgument'
            # A command the cache does not know has to be looked up by the session, which is busy.
            $unknown = Hover 'Get-PowUnknown -Name ' 21 Command
            $unknown.Status | Should -Be ([PowerShellLsp.Worker.CompletionStatus]::Invoking)
            $unknown.Purpose | Should -Be 'command help'
            (Complete 'Get-PowUnknown').Purpose | Should -BeLike 'command completion*'
            (Complete '$PowUnknown').Purpose | Should -BeLike 'variable completion*'
            (Complete '$PowCachedValue.').Purpose | Should -Be 'member or path completion'
        } finally {
            if (-not $session.HasExited) {
                $session.StandardInput.WriteLine('release')
            }
            $session.WaitForExit(10000) | Should -BeTrue
        }
        $session.StandardError.ReadToEnd() | Should -BeNullOrEmpty
    }
}

Describe 'PowerShell terminal $psEditor' {
    It 'maps the PSES-shaped object model to editor requests' {
        $protocol = Join-Path $module 'lib/WorkerProtocol.dll'
        Add-Type -ReferencedAssemblies $protocol, 'System.IO.Pipes', 'System.Collections.Concurrent', 'System.Threading', 'System.Runtime', 'System.Memory' -CompilerOptions '/nowarn:CS1701' -TypeDefinition @'
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using PowerShellLsp.Worker;
public sealed class PowFakeEditor {
    public readonly ConcurrentQueue<EditorRequest> Requests = new ConcurrentQueue<EditorRequest>();
    public PowFakeEditor(string name, CancellationToken token) { Listening = Listen(name, token); }
    public Task Listening { get; }
    private async Task Listen(string name, CancellationToken token) {
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        while (!token.IsCancellationRequested) {
            await pipe.WaitForConnectionAsync(token);
            var request = await EditorProtocol.ReceiveRequestAsync(pipe, token);
            Requests.Enqueue(request);
            var context = new EditorContext("file:///work/a.ps1", "/work/a.ps1", "powershell", 7, "Get-Item\r\nab\ud83d\ude00c",
                new EditorRange(new EditorPosition(1, 1), new EditorPosition(1, 4)), new EditorPosition(1, 4));
            var reply = request.Kind switch {
                EditorRequestKind.GetEditorContext => new EditorReply(EditorProtocol.Version, EditorStatus.Succeeded, context),
                EditorRequestKind.GetWorkspacePaths => new EditorReply(EditorProtocol.Version, EditorStatus.Succeeded, Paths: new[] { "/work" }),
                EditorRequestKind.SetStatusBarMessage => new EditorReply(EditorProtocol.Version, EditorStatus.Unsupported),
                EditorRequestKind.SetSelection => new EditorReply(EditorProtocol.Version, EditorStatus.DocumentChanged),
                _ => new EditorReply(EditorProtocol.Version, EditorStatus.Succeeded),
            };
            await EditorProtocol.SendAsync(pipe, reply, token);
            pipe.Disconnect();
        }
    }
}
'@
        $name = 'pow-e-' + [guid]::NewGuid().ToString('N')
        $token = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
        $cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(60))
        $editor = [PowFakeEditor]::new($name, $cancel.Token)
        $directory = [IO.Directory]::CreateDirectory((Join-Path $TestDrive 'pseditor'))
        $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
        $command = @'
Import-Module $env:POW_TEST_MODULE
Start-TerminalSession
$context = $psEditor.GetEditorContext()
$file = $context.CurrentFile
[ordered]@{
    Type = $psEditor.GetType().FullName
    Path = $file.Path
    Language = $file.Language
    WorkspacePath = $file.WorkspacePath
    WorkspaceRoot = $psEditor.Workspace.Path
    Selected = "$($context.SelectedRange)"
    Cursor = "$($context.CursorPosition)"
    SelectedText = $file.GetText($context.SelectedRange)
    Lines = $file.GetTextLines()
    Ast = $file.Ast.EndBlock.Statements.Count
} | ConvertTo-Json -Compress
$file.InsertText('x')
$file.InsertText('y', 1, 9)
$psEditor.Window.ShowWarningMessage('careful')
$psEditor.Workspace.NewFile('new')
$psEditor.Workspace.CloseFile('untitled:Untitled-1')
$psEditor.Workspace.SaveFile('./[a].ps1', './b.ps1')
foreach ($call in { $psEditor.Window.SetStatusBarMessage('busy', 10) }, { $context.SetSelection(1, 1, 1, 2) },
        { $psEditor.Workspace.CloseFile('Env:PATH') }, { $file.InsertText('z', 0, 1) }) {
    try { & $call; 'unexpected success' } catch {
        $problem = if ($_.Exception.InnerException) { $_.Exception.InnerException } else { $_.Exception }
        $problem.GetType().Name + ': ' + $problem.Message
    }
}
'@
        foreach ($argument in '-NoProfile', '-Command', $command) {
            $start.ArgumentList.Add($argument)
        }
        $start.WorkingDirectory = $directory.FullName
        $start.Environment['POW_TEST_MODULE'] = Join-Path $module 'Pow.psd1'
        $start.Environment['POW_SESSION_PIPE'] = 'pow-' + [guid]::NewGuid().ToString('N')
        $start.Environment['POW_SESSION_SECRET'] = [guid]::NewGuid().ToString('N')
        $start.Environment['POW_EDITOR_PIPE'] = $name
        $start.Environment['POW_EDITOR_TOKEN'] = [Convert]::ToHexString($token)
        $start.RedirectStandardError = $true
        $start.RedirectStandardOutput = $true
        try {
            $session = [Diagnostics.Process]::Start($start)
            $output = $session.StandardOutput.ReadToEndAsync()
            $session.WaitForExit(30000) | Should -BeTrue
            $session.StandardError.ReadToEnd() | Should -BeNullOrEmpty
            $lines = $output.GetAwaiter().GetResult() -split '\r?\n' | Where-Object { $_ }
            $result = $lines[0] | ConvertFrom-Json
            $result.Type | Should -Be 'Pow.Editor.EditorObject'
            $result.Path | Should -Be '/work/a.ps1'
            $result.Language | Should -Be 'powershell'
            $result.WorkspacePath | Should -Be 'a.ps1'
            $result.WorkspaceRoot | Should -Be '/work'
            $result.Selected | Should -Be '2:2-2:5'
            $result.Cursor | Should -Be '2:5'
            $result.SelectedText | Should -Be "b$([char]::ConvertFromUtf32(0x1F600))"
            $result.Lines | Should -Be @('Get-Item', "ab$([char]::ConvertFromUtf32(0x1F600))c")
            $result.Ast | Should -Be 2
            $lines[1] | Should -Match '^NotSupportedException: SetStatusBarMessage is unsupported by this editor'
            $lines[2] | Should -Match '^InvalidOperationException: .*GetEditorContext'
            $lines[3] | Should -Match '^ArgumentException: CloseFile requires a local filesystem path'
            $lines[4] | Should -Match '^ArgumentOutOfRangeException'
            $lines | Should -Not -Contain 'unexpected success'

            $requests = $editor.Requests.ToArray()
            $requests | ForEach-Object { [Convert]::ToHexString($_.Token) } | Select-Object -Unique |
                Should -Be ([Convert]::ToHexString($token))
            $kinds = $requests.Kind | ForEach-Object ToString
            $kinds | Should -Be @('GetEditorContext', 'GetWorkspacePaths', 'GetWorkspacePaths', 'InsertText', 'InsertText',
                'ShowMessage', 'NewFile', 'CloseFile', 'SaveFile', 'SetStatusBarMessage', 'SetSelection')
            $inserts = $requests | Where-Object Kind -EQ 'InsertText'
            $inserts[0].Uri | Should -Be 'file:///work/a.ps1'
            $inserts[0].DocumentVersion | Should -Be 7
            "$($inserts[0].Range.Start.Line),$($inserts[0].Range.Start.Character),$($inserts[0].Range.End.Character)" |
                Should -Be '1,1,4'
            "$($inserts[1].Range.Start.Line),$($inserts[1].Range.Start.Character)" | Should -Be '0,8'
            $requests[5].Level | Should -Be 'Warning'
            $requests[5].Text | Should -Be 'careful'
            $requests[6].Text | Should -Be 'new'
            $requests[7].Uri | Should -Be 'untitled:Untitled-1'
            # The child process may report its working directory through a different symbolic link.
            foreach ($case in @{ Path = $requests[8].Path; Leaf = '[a].ps1' }, @{ Path = $requests[8].Target; Leaf = 'b.ps1' }) {
                [IO.Path]::IsPathFullyQualified($case.Path) | Should -BeTrue
                [IO.Path]::GetFileName($case.Path) | Should -Be $case.Leaf
                [IO.Path]::GetFileName([IO.Path]::GetDirectoryName($case.Path)) | Should -Be $directory.Name
            }
            $requests[9].Timeout | Should -Be 10
        } finally {
            if ($session -and -not $session.HasExited) {
                $session.Kill()
            }
            $cancel.Cancel()
        }
    }
}

Describe 'PowerShell AST analysis' {
    It 'reports a useful parse error for an incomplete function' {
        $result = Get-PowAnalysis -Text 'function Invoke-Test {'

        $result.Diagnostics | Should -HaveCount 1
        $result.Diagnostics[0].Code | Should -Be 'MissingEndCurlyBrace'
        $result.Diagnostics[0].Start | Should -BeGreaterThan 0
    }

    Describe 'Specter formatting' {
        It 'formats through runspace-free Specter rules using editor indentation options' {
            $script = "if(`$true){`n`$value=1`n}`n"
            $options = [PowerShellLsp.Worker.FormatOptions]::new(2, $true, $null)
            $result = [Pow.Module.RuleAnalysis]::FormatBuiltin($script, $options)

            $result.Error | Should -BeNullOrEmpty
            $result.Edits | Should -Not -BeNullOrEmpty
            $formatted = $script
            foreach ($edit in @($result.Edits | Sort-Object Start -Descending)) {
                $formatted = $formatted.Remove($edit.Start, $edit.End - $edit.Start).Insert($edit.Start, $edit.NewText)
            }
            $formatted | Should -BeExactly "if (`$true) {`n  `$value = 1`n}`n"
        }

        It 'applies the <Expected> preset with configuration over the editor fallback' -ForEach @(
            @{ Configuration = $null; Fallback = 'otbs'; Expected = 'OTBS' }
            @{ Configuration = '{"Preset":"Allman"}'; Fallback = 'OTBS'; Expected = 'Allman' }
            @{ Configuration = "@{ Preset = 'stroustrup' }"; Psd = $true; Fallback = 'Allman'; Expected = 'Stroustrup' }
            @{ Configuration = '{"Preset":"Allman","Rules":{"PS/PlaceOpenBrace":{"OnSameLine":true}}}'; Fallback = $null; Expected = 'Stroustrup' }
        ) {
            $script = "if (`$true)`n{`n`$value = 1`n}`nelse {`n`$value = 2`n}`n"
            $specter = if ($Configuration) { [PowerShellLsp.Worker.SpecterOptions]::new($Configuration, [bool]$Psd, $null, $null) }
            $options = [PowerShellLsp.Worker.FormatOptions]::new(4, $true, $null, $false, $null, $specter, $Fallback)
            $result = [Pow.Module.RuleAnalysis]::FormatBuiltin($script, $options)

            $result.Error | Should -BeNullOrEmpty
            $formatted = $script
            foreach ($edit in @($result.Edits | Sort-Object Start -Descending)) {
                $formatted = $formatted.Remove($edit.Start, $edit.End - $edit.Start).Insert($edit.Start, $edit.NewText)
            }
            $formatted | Should -BeExactly @{
                OTBS       = "if (`$true) {`n    `$value = 1`n} else {`n    `$value = 2`n}`n"
                Allman     = "if (`$true)`n{`n    `$value = 1`n}`nelse`n{`n    `$value = 2`n}`n"
                Stroustrup = "if (`$true) {`n    `$value = 1`n}`nelse {`n    `$value = 2`n}`n"
            }[$Expected]
        }

        It 'reports an invalid preset <Configuration> instead of using the editor fallback' -ForEach @(
            @{ Configuration = '{"Preset":"Banner"}' }
            @{ Configuration = '{"Preset":""}' }
            @{ Configuration = '{"Preset":null}' }
        ) {
            $specter = [PowerShellLsp.Worker.SpecterOptions]::new($Configuration, $false, $null, $null)
            $options = [PowerShellLsp.Worker.FormatOptions]::new(4, $true, $null, $false, $null, $specter, 'OTBS')
            [Pow.Module.RuleAnalysis]::FormatBuiltin("if (`$true) {}`n", $options).Error | Should -Not -BeNullOrEmpty
        }
    }

    It 'finds nested function definitions but not function text in a here-string' {
        $script = @'
function Outer {
    @"
function Fake {
}
"@
    function Inner {
    }
}
'@
        $result = Get-PowAnalysis -Text $script

        $result.Diagnostics | Should -BeNullOrEmpty
        $result.Functions.Name -join ',' | Should -Be 'Outer,Inner'
        $result.Folds | Should -HaveCount 2

        $outline = Get-PowAnalysis -Text $script -SymbolsOnly
        $outline.Functions.Name -join ',' | Should -Be 'Outer,Inner'
        $outline.Folds | Should -BeNullOrEmpty
        $outline.Highlights | Should -BeNullOrEmpty
    }

    It 'links only plain invocations of unique script-level functions' {
        $script = @'
function Get-Thing($Name) {}
get-thing -Name 'value'
& 'Get-Thing'
SomeModule\Get-Thing
function Other { Get-Thing }
function Duplicate {}
function Duplicate {}
Duplicate
'@
        $analysis = Get-PowAnalysis -Text $script
        $analysis.HasDynamicInvocation | Should -BeTrue
        $occurrences = $analysis.Occurrences
        $occurrences.Name -join ',' | Should -BeExactly 'Get-Thing,Other,get-thing'
        $occurrences.Where({ -not $_.Declaration }) | Should -HaveCount 1
        $call = $occurrences[-1]
        $script.Substring($call.Start, $call.End - $call.Start) | Should -BeExactly 'get-thing'
        $occurrences[0].Parameters | Should -BeExactly 'Name'
        $call.NamedArguments.Name | Should -BeExactly 'Name'
    }

    It 'lists bare command calls and function name extents for workspace navigation' {
        $script = @'
function global:Get-Shared {}
Get-Shared -Name x
& 'Get-Shared'
SomeModule\Get-Shared
.\Get-Shared.ps1
function Outer { get-shared }
'@
        foreach ($analysis in (Get-PowAnalysis -Text $script), (Get-PowAnalysis -Text $script -SymbolsOnly)) {
            $analysis.CommandCalls.Name -join ',' | Should -BeExactly 'Get-Shared,get-shared'
            $call = $analysis.CommandCalls[0]
            $script.Substring($call.Start, $call.End - $call.Start) | Should -BeExactly 'Get-Shared'
            $function = $analysis.Functions[0]
            $script.Substring($function.NameStart, $function.NameEnd - $function.NameStart) | Should -BeExactly 'global:Get-Shared'
        }
    }

    It 'links explicit file dependencies but not dynamic or working-directory-relative calls' {
        $script = @'
. "$PSScriptRoot/space name.ps1"
& "${PSScriptRoot}/tool.ps1"
. "./working-directory.ps1"
. "$PSScriptRoot/$name.ps1"
. "$PSScriptRoot/*.ps1"
Write-Output "$PSScriptRoot/not-a-call.ps1"
'@
        $links = (Get-PowAnalysis -Text $script).Links
        $links.RelativePath -join ',' | Should -BeExactly './space name.ps1,./tool.ps1'
        $script.Substring($links[0].Start, $links[0].End - $links[0].Start) |
            Should -BeExactly '"$PSScriptRoot/space name.ps1"'
    }

    It 'defers potential resolving constructs for analysis, indexing, and formatting: <Source>' -ForEach @(
        @{ Source = "UsInG MoDuLe './sample.psm1'" }
        @{ Source = 'using assembly ./sample.dll' }
        @{ Source = 'configuration Sample {}' }
        @{ Source = '# using module is intentionally not recognized as a comment by the guard' }
    ) {
        $text = "$Source`nfunction Get-Sample {}`n"
        $analysis = Get-PowAnalysis -Text $text
        $analysis.Diagnostics | Should -HaveCount 1
        $analysis.Diagnostics[0].Code | Should -Be 'PowerShellLspStaticParseDeferred'
        $analysis.Functions | Should -BeNullOrEmpty
        $analysis.Links | Should -BeNullOrEmpty
        $analysis.ParameterVariableUses | Should -BeNullOrEmpty
        (Get-PowAnalysis -Text $text -SymbolsOnly).Functions | Should -BeNullOrEmpty
        $outline = Get-PowAnalysis -Text "$text`nclass Sample { [int] `$Value }" -IncludeOutline
        $outline.Diagnostics[0].Code | Should -Be 'PowerShellLspStaticParseDeferred'
        $outline.TypeInfo | Should -BeNullOrEmpty
        $outline.Outline | Should -BeNullOrEmpty

        $options = [PowerShellLsp.Worker.FormatOptions]::new(4, $true, $null)
        $format = [Pow.Module.RuleAnalysis]::FormatBuiltin($text, $options)
        $format.Error | Should -Match '^Static analysis was skipped'
        $format.Edits | Should -BeNullOrEmpty
    }

    It 'continues analyzing a namespace directive and normal type constraints' {
        $analysis = Get-PowAnalysis -Text "using namespace System`nfunction Get-Sample([string] `$Name, [switch] `$Short) {}"
        $analysis.Diagnostics | Should -BeNullOrEmpty
        $analysis.Functions.Name | Should -Be 'Get-Sample'
    }

    It 'distinguishes a direct dot-source from ordinary links and suppresses unresolved imports' {
        $library = '. "$PSScriptRoot/helper.ps1"'
        $conditional = 'if ($true) { . "$PSScriptRoot/alternate.ps1" }'
        $call = 'Get-ImportedValue'
        $text = "$library`n$call`nfunction Local { Get-InFunction }"
        $analysis = Get-PowAnalysis -Text $text
        $analysis.Links[0].DotSourceStart | Should -Be 0
        $analysis.ExternalCalls.Name | Should -BeExactly $call
        $analysis.HasDynamicInvocation | Should -BeTrue

        $analysis = Get-PowAnalysis -Text "$library`n$conditional`n$call"
        $analysis.Links[1].DotSourceStart | Should -BeNullOrEmpty
        $analysis.ExternalCalls | Should -BeNullOrEmpty
    }

    It 'projects a local base type and references without treating strings or arrays as type uses' {
        $script = @'
[Obsolete()] class Parent {}
class Child : parent { [Parent] $Value }
enum Shade { Red }
[CHILD]::new()
[Child[]] $items = @()
"[Child]"
'@
        $types = (Get-PowAnalysis -Text $script).TypeInfo
        $types.Definitions.Name -join ',' | Should -BeExactly 'Parent,Child,Shade'
        $types.Definitions[1].BaseName | Should -BeExactly 'parent'
        $types.Definitions[2].IsEnum | Should -BeTrue
        $parent = $types.Definitions[0]
        $script.Substring($parent.NameStart, $parent.NameEnd - $parent.NameStart) | Should -BeExactly 'Parent'
        $types.References.Name -join ',' | Should -BeExactly 'parent,Parent,CHILD'
    }

    It 'only projects explicit members for full analysis with an outline' {
        $script = @'
class Sample {
    static [int] ${Value}
    [int] $script:Scoped
    [void] Return() {}
}
class Empty {}
enum Shade { Red = 12 }
'@
        $ordinary = Get-PowAnalysis -Text $script
        $ordinary.TypeInfo.Definitions[0].Members | Should -BeNullOrEmpty
        $index = Get-PowAnalysis -Text $script -SymbolsOnly -IncludeOutline
        $index.TypeInfo.Definitions.Name -join ',' | Should -BeExactly 'Sample,Empty,Shade'
        $index.TypeInfo.Definitions[0].Members | Should -BeNullOrEmpty
        $outline = Get-PowAnalysis -Text $script -IncludeOutline
        $members = $outline.TypeInfo.Definitions[0].Members
        $members.Name -join ',' | Should -BeExactly 'Value,Scoped,Return'
        ($members | ForEach-Object { $script.Substring($_.NameStart, $_.NameEnd - $_.NameStart) }) -join ',' |
            Should -BeExactly '${Value},$script:Scoped,Return'
        $outline.TypeInfo.Definitions[1].Members | Should -BeNullOrEmpty
    }

    It 'projects positional hints only for simple local calls with literal arguments' {
        $script = @'
function Show-Pair($First, $Second) {}
Show-Pair 'a🦚 b' 42
Show-Pair -First apple -Second 42
Show-Pair @parameters
Show-Pair 'apple' (Get-Date)
Show-Pair 'apple' 42 | Write-Output
Show-Pair 'apple' > out.txt
Show-Pair 'apple' -42
Show-Pair 'apple' 42 43
function Show-Explicit { [CmdletBinding(PositionalBinding=$false)] param($Name) }
Show-Explicit apple
'@
        $script = $script -replace '\r?\n', "`r`n"
        $hints = @((Get-PowAnalysis -Text $script).Occurrences.PositionalHints.Where({ $null -ne $_ }))
        $hints.Name -join ',' | Should -BeExactly 'First,Second'
        $hints.ParameterIndex -join ',' | Should -BeExactly '0,1'
        $hints.Start | Should -Be @($script.IndexOf("'a🦚 b'"), $script.IndexOf('42'))
        ($hints | ForEach-Object { $script.Substring($_.Start, $_.End - $_.Start) }) -join ',' |
            Should -BeExactly "'a🦚 b',42"
    }

    It 'records calls owned by a unique script-level function but not nested script blocks' {
        $script = @'
function Get-Leaf {}
function Get-Root {
    Get-Leaf
    Write-Output { Get-Leaf }
    function Nested { Get-Leaf }
}
Get-Leaf
'@
        $calls = (Get-PowAnalysis -Text $script).FunctionCalls
        $calls | Should -HaveCount 1
        $calls[0].Caller | Should -BeExactly 'Get-Root'
        $calls[0].Callee | Should -BeExactly 'Get-Leaf'
        $calls[0].Start | Should -Be ($script.IndexOf('    Get-Leaf') + 4)
    }

    It 'projects exact variable and parameter spans only for direct uses in each unique function' {
        $script = @'
function First([string] $Name = $Name) {
    'é😀'; $nAME
    Write-Output "$Name" @Name $env:Name { $Name }
    function Nested($Name) { $Name }
}
function Second { param([ValidateScript({ $Name })] ${Name}) if ($true) { $NAME } }
$Name
'@
        $analysis = Get-PowAnalysis -Text $script
        $analysis.Diagnostics | Should -BeNullOrEmpty
        $uses = $analysis.ParameterVariableUses
        $uses | Should -HaveCount 2
        ($uses | ForEach-Object { $script.Substring($_.Start, $_.End - $_.Start) }) -join ',' |
            Should -BeExactly '$nAME,$NAME'
        ($uses | ForEach-Object { $script.Substring($_.Declaration.Start, $_.Declaration.End - $_.Declaration.Start) }) -join ',' |
            Should -BeExactly '$Name,${Name}'
        $uses.Declaration.Start | Should -Be @($script.IndexOf('$Name'), $script.IndexOf('${Name}'))
        (Get-PowAnalysis -Text $script -SymbolsOnly).ParameterVariableUses | Should -BeNullOrEmpty
        (Get-PowAnalysis -Text "$script`n& `$command").ParameterVariableUses | Should -BeNullOrEmpty
        (Get-PowAnalysis -Text "$script`nif (").ParameterVariableUses | Should -BeNullOrEmpty
    }

    It 'projects scope-aware variable bindings and blocks rename for shadowed or dynamic names' {
        $script = "`$count = 1`nfunction Show { `$count = 2; `$count; `$other }`n`"`$count`"; `$other = 3`nSet-Variable -Name taken -Value 1; `$taken"
        $variables = (Get-PowAnalysis -Text $script).Variables
        $variables | Should -Not -BeNullOrEmpty
        $describe = { param($binding) '{0}:{1}' -f $binding.Name, $binding.Renameable }
        $variables.Bindings.ForEach({ & $describe $_ }) | Sort-Object | Should -Be @(
            'count:False', 'count:False', 'other:True', 'taken:False')
        $other = [array]::IndexOf($variables.Bindings.Name, 'other')
        $uses = $variables.Occurrences | Where-Object Binding -EQ $other
        $uses.Kind | Should -Be @('Read', 'Write')
        $script.Substring($uses[0].NameStart, $uses[0].NameEnd - $uses[0].NameStart) | Should -Be 'other'
        $variables.DynamicNames | Should -Be @('taken')
        (Get-PowAnalysis -Text "$script`nif (").Variables | Should -BeNullOrEmpty
        (Get-PowAnalysis -Text $script -SymbolsOnly).Variables | Should -BeNullOrEmpty
    }

    It 'caps parameter variable uses without failing the analysis' {
        $limit = [PowerShellLsp.Worker.AnalysisProtocol]::MaximumParameterVariableUses
        $script = 'function Show-Example($Name) {' + ('$Name;' * ($limit + 1)) + '}'
        $analysis = Get-PowAnalysis -Text $script
        $analysis.Diagnostics | Should -BeNullOrEmpty
        $analysis.ParameterVariableUses | Should -HaveCount $limit
        $analysis.ParameterVariableUses[-1].Start | Should -Be ($script.LastIndexOf('$Name') - '$Name;'.Length)
    }

    It 'projects script parameter uses only in the direct script scope with exact spans' {
        $script = @'
param([ValidateScript({ $Name })][string] $Name = $Name)
'é😀'; $nAME
if ($true) { $NAME }
Write-Output { $Name } "$Name $($Name)" @Name $using:Name $local:Name $script:Name $env:Name ${Name}
function Nested { $Name }
function HasOwn($Name) { $Name }
'$Name' # $Name
'@
        $analysis = Get-PowAnalysis -Text $script
        $analysis.Diagnostics | Should -BeNullOrEmpty
        $uses = $analysis.ParameterVariableUses
        $uses | Should -HaveCount 3
        $declaration = $script.IndexOf('$Name =')
        $scriptUses = $uses.Where({ $_.Declaration.Start -eq $declaration })
        $scriptUses.Start | Should -Be @($script.IndexOf('$nAME'), $script.IndexOf('$NAME'))
        ($scriptUses | ForEach-Object { $script.Substring($_.Start, $_.End - $_.Start) }) -join ',' | Should -BeExactly '$nAME,$NAME'
        $scriptUses.Declaration.End | Should -Be @(($declaration + 5), ($declaration + 5))
        (Get-PowAnalysis -Text $script -SymbolsOnly).ParameterVariableUses | Should -BeNullOrEmpty
    }

    It 'runs dynamic invocation detection for scripts with parameters even without functions or static imports' {
        foreach ($command in '& $command', '. $scriptPath', 'Invoke-Expression $command') {
            $analysis = Get-PowAnalysis -Text "param(`$Name)`n`$Name`n$command"
            $analysis.Diagnostics | Should -BeNullOrEmpty
            $analysis.HasDynamicInvocation | Should -BeTrue
            $analysis.ParameterVariableUses | Should -BeNullOrEmpty
            (Get-PowAnalysis -Text $command).HasDynamicInvocation | Should -BeFalse
        }
        $script = 'param($Name); $Name' + "`n" + '. "$PSScriptRoot/helper.ps1"' + "`nGet-ImportedValue"
        $analysis = Get-PowAnalysis -Text $script
        $analysis.HasDynamicInvocation | Should -BeTrue
        $analysis.ParameterVariableUses | Should -BeNullOrEmpty
        $analysis.ExternalCalls.Name | Should -BeExactly 'Get-ImportedValue'
    }

    It 'shares the parameter variable use cap without displacing function uses' {
        $limit = [PowerShellLsp.Worker.AnalysisProtocol]::MaximumParameterVariableUses
        $script = 'param($Name);' + ('$Name;' * $limit) + 'function HasOwn($Other) { $Other }'
        $uses = (Get-PowAnalysis -Text $script).ParameterVariableUses
        $uses | Should -HaveCount $limit
        $uses.Where({ $_.Start -eq $script.LastIndexOf('$Other') }) | Should -HaveCount 1
        $uses.Where({ $_.Declaration.Start -eq $script.IndexOf('$Name') }) | Should -HaveCount ($limit - 1)
    }

    It 'runs compiled custom rules without the runspace marker in the rule worker' {
        $lib = Join-Path $module 'lib'
        $dll = Join-Path $TestDrive 'CompiledRule.dll'
        Add-Type -IgnoreWarnings -WarningAction Ignore -OutputAssembly $dll -ReferencedAssemblies (Join-Path $lib 'Specter.Api.dll'), System.Management.Automation, System.Linq, System.Collections, System.Runtime -TypeDefinition @'
using System.Collections.Generic;
using System.Linq;
using System.Management.Automation.Language;
using Specter;
using Specter.Rules;

[Rule("NoGetDateCompiled", "Avoid Get-Date.")]
public sealed class NoGetDateCompiled : ScriptRule
{
    public NoGetDateCompiled(RuleInfo ruleInfo) : base(ruleInfo) { }

    public override IEnumerable<ScriptDiagnostic> AnalyzeScript(Ast ast, IReadOnlyList<Token> tokens, string scriptPath) =>
        ast.FindAll(node => node is CommandAst command && command.GetCommandName() == "Get-Date", true)
            .Select(node => (ScriptDiagnostic)CreateDiagnostic("Avoid Get-Date.", node))
            .ToList();
}
'@
        # Analyze in a child process: a loaded assembly stays locked on Windows, which would block TestDrive cleanup.
        $json = & ([Environment]::ProcessPath) -NoProfile -NonInteractive -Command {
            param($Manifest, $Dll)
            Import-Module $Manifest
            $analyzer = [Pow.Module.RuleAnalysis]::CreateWorkerAnalyzer([string[]]@($Dll))
            ConvertTo-Json -InputObject @([Pow.Module.RuleAnalysis]::Analyze($analyzer, "Get-Date`n", $null)) -Compress
        } -args (Join-Path $module 'Pow.psd1'), $dll 2>$null
        $LASTEXITCODE | Should -Be 0
        $findings = @($json | ConvertFrom-Json)

        $findings.Code | Should -Be 'NoGetDateCompiled'
        $findings[0].Start | Should -Be 0
        $findings[0].End | Should -Be 8
    }

    It 'truncates custom rule messages to the rule protocol limit' {
        $rule = Join-Path $TestDrive 'LongMessageRule.psm1'
        Set-Content -LiteralPath $rule -Value @'
function Measure-LongMessage {
    [CmdletBinding()]
    [OutputType([object[]])]
    param([Parameter(Mandatory)][System.Management.Automation.Language.ScriptBlockAst]$ScriptBlockAst)
    [pscustomobject]@{ Message = 'x' * 9000; Extent = $ScriptBlockAst.Extent; RuleName = 'LongMessage'; Severity = 'Warning' }
}
Export-ModuleMember -Function Measure-LongMessage
'@
        $analyzer = [Pow.Module.RuleAnalysis]::CreateWorkerAnalyzer([string[]]@($rule))
        $findings = @([Pow.Module.RuleAnalysis]::Analyze($analyzer, "Get-Date`n", $null))

        $findings.Count | Should -Be 1
        $findings[0].Message.Length | Should -Be ([PowerShellLsp.Worker.RuleProtocol]::MaximumMessageLength)
    }
}
