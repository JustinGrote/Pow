<#
.PARAMETER SharedTerminal
Compare the native shared terminal with PSES in fresh, private tmux sessions on Linux.
Requires -PsesStartScript and tmux. Both samples check a terminal-defined completion,
an interactive script breakpoint, and a stopped Watch value. The harness stops its
own terminal and processes after inspection; resume and detach are not measured.

.PARAMETER ObsoleteWork
Run only the Linux static-analysis cancellation and recovery scenario (requires python3).
Each sample warms the worker with an outline and holds real worker replies to check client
cancellation and edit invalidation. The recovery interval starts after the last edit is
sent and includes the invalidation acknowledgement and controlled release of the obsolete
reply. Use -EditBurstSize to override 16 edits.

.PARAMETER LinuxResources
Run only the Linux server-tree resource scenario. Example (from the repository root):
pwsh -NoLogo -NoProfile -File scripts/Measure-Initialization.ps1 -ServerPath artifacts/parser-boundary/server/powershell-lsp -LinuxResources -Iterations 5 -ResourceRounds 60

Each iteration starts a fresh server. After initialize, measure 1 second idle, then
verify the first outline of the untitled 128-function edit fixture. Measure 1 second
idle with the static worker warm, then pace one incremental rename and verified
outline per 100 ms slot (no overlap; late slots start as soon as possible).
The client advertises pull diagnostics to avoid diagnostic pushes but requests only outlines.

Sum server-tree PSS from smaps_rollup at phase start and every slot end, after any reply.
Steady PSS is the median of those snapshots within a phase; peak is the highest
sample, not a high-water mark. CPU is the change in summed /proc user/system ticks
for the server and its descendants over each phase; 100% is one logical CPU. These
are phase measurements: startup, first outline and shutdown are not measured.
Only the server tree is counted, not this client. Between-snapshot excursions and
short-lived descendants may be missed. Unreadable/raced samples or a sampled tree
change within a phase fail the run rather than produce a partial total.

The JSON report includes per-run counts and nearest-rank p50/p95 across runs,
except edit/outline latency percentiles, which pool the verified edit replies.
Idle CPU readings of zero mean no increase at the kernel tick granularity.

.PARAMETER CgroupPeak
With LinuxResources, start each server in a fresh systemd user scope with cgroup
v2 memory accounting. Report kernel-accounted peak bytes from process launch
through the last measured phase, before shutdown. This includes charged cache
and kernel memory and is separate from sampled PSS. Use a direct pwsh executable
if the launcher moves PowerShell to another cgroup.

.PARAMETER ResourceRounds
Number of edit/outline pairs per LinuxResources iteration (default 60).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ServerPath,
    [string] $PsesStartScript,
    [string] $PowerShellPath = (Get-Command pwsh -CommandType Application -TotalCount 1 -ErrorAction Stop).Source,
    [string] $OutlineFixture,
    [ValidateRange(1, 512)]
    [int] $WorkspaceFiles,
    [ValidateRange(1, 200)]
    [int] $Iterations = 10,
    [ValidateRange(1, 512)]
    [int] $EditBurstSize,
    [switch] $ObsoleteWork,
    [switch] $LinuxResources,
    [switch] $CgroupPeak,
    [ValidateRange(1, 512)]
    [int] $ResourceRounds = 60,
    [switch] $StandaloneDebug,
    [switch] $SharedTerminal,
    [switch] $AssertBudget
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Send-FramedMessage($Stream, [hashtable] $Message) {
    $payload = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $Message -Depth 20 -Compress))
    $header = [Text.Encoding]::ASCII.GetBytes("Content-Length: $($payload.Length)`r`n`r`n")
    $Stream.Write($header)
    $Stream.Write($payload)
    $Stream.Flush()
}

function Read-FramedMessage($Stream, [Threading.CancellationToken] $CancellationToken) {
    $header = [Text.StringBuilder]::new()
    $one = [byte[]]::new(1)
    do {
        if ($header.Length -ge 8192) { throw 'Protocol frame header too large.' }
        $null = $Stream.ReadExactlyAsync($one, $CancellationToken).AsTask().GetAwaiter().GetResult()
        [void] $header.Append([char] $one[0])
    } until ($header.ToString().EndsWith("`r`n`r`n", [StringComparison]::Ordinal))
    if ($header.ToString() -notmatch '(?im)^Content-Length: *([0-9]+)\r?$') {
        throw 'Missing protocol Content-Length header.'
    }

    $length = [int] $Matches[1]
    if ($length -lt 1 -or $length -gt 4MB) { throw "Invalid protocol frame length: $length." }
    $payload = [byte[]]::new($length)
    $null = $Stream.ReadExactlyAsync($payload, $CancellationToken).AsTask().GetAwaiter().GetResult()
    return ConvertFrom-Json -AsHashtable ([Text.Encoding]::UTF8.GetString($payload))
}

function Read-LspReply($Stream, [Threading.CancellationToken] $CancellationToken) {
    do {
        $message = Read-FramedMessage $Stream $CancellationToken
        if ($message.Contains('method') -and $message.Contains('id')) {
            throw "Unexpected server request during benchmark: $($message.method)."
        }
    } until ($message.Contains('id'))
    return $message
}

function Read-LspResponse($Stream, [int] $Id, [Threading.CancellationToken] $CancellationToken) {
    do { $message = Read-LspReply $Stream $CancellationToken } until ($message.id -eq $Id)
    if ($message.Contains('error')) { throw ($message.error | ConvertTo-Json -Compress) }
    if (-not $message.Contains('result')) { throw "LSP response $Id has no result." }
    return $message
}

function Invoke-DapRequest($Connection, [int] $Id, [string] $Command, [hashtable] $Arguments = @{}) {
    Send-FramedMessage $Connection.Input @{ seq = $Id; type = 'request'; command = $Command; arguments = $Arguments }
    do {
        $message = Read-FramedMessage $Connection.Output $Connection.CancellationToken
        if ($message.type -eq 'event' -and $message.event -in 'initialized', 'stopped', 'terminated') {
            $Connection.Events.Enqueue($message)
        }
    } while ($message.type -eq 'event')
    if ($message.type -ne 'response' -or $message.request_seq -ne $Id -or $message.command -ne $Command -or -not $message.success) {
        throw "Unexpected DAP response to $Command`: $($message | ConvertTo-Json -Compress)"
    }
    return $message
}

function Wait-DapEvent($Connection, [string] $Event) {
    do {
        $message = if ($Connection.Events.Count) { $Connection.Events.Dequeue() } else {
            Read-FramedMessage $Connection.Output $Connection.CancellationToken
        }
        if ($message.type -ne 'event' -or ($message.event -eq 'terminated' -and $Event -ne 'terminated')) {
            throw "Unexpected DAP message while waiting for $Event`: $($message | ConvertTo-Json -Compress)"
        }
    } until ($message.event -eq $Event)
    return $message
}

function Measure-StandaloneDebug($InputStream, $OutputStream, $CancellationToken, [Diagnostics.Stopwatch] $Clock,
    [string] $Script, [switch] $WatchVariable) {
    $connection = @{
        Input = $InputStream; Output = $OutputStream; CancellationToken = $CancellationToken
        Events = [Collections.Generic.Queue[hashtable]]::new()
    }
    $null = Invoke-DapRequest $connection 1 initialize @{
        adapterID = 'PowerShell'; linesStartAt1 = $true; columnsStartAt1 = $true; pathFormat = 'path'
    }
    $initialized = $Clock.Elapsed.TotalMilliseconds
    $null = Invoke-DapRequest $connection 2 launch @{ script = $script }
    $null = Wait-DapEvent $connection initialized
    $points = Invoke-DapRequest $connection 3 setBreakpoints @{
        source = @{ path = $script }; breakpoints = @(@{ line = 2 })
    }
    if (-not $points.body.breakpoints[0].verified) { throw 'The benchmark breakpoint was not verified.' }
    $null = Invoke-DapRequest $connection 4 configurationDone
    $stop = Wait-DapEvent $connection stopped
    $firstStop = $Clock.Elapsed.TotalMilliseconds
    if ($stop.body.reason -ne 'breakpoint' -or $stop.body.threadId -ne 1) { throw 'Expected a PowerShell breakpoint stop.' }
    $stack = Invoke-DapRequest $connection 5 stackTrace @{ threadId = 1 }
    $frame = $stack.body.stackFrames[0]
    if ($frame.source.path -cne $script -or $frame.line -ne 2) { throw 'The debugger stopped at the wrong line.' }
    $inspection = if ($WatchVariable) {
        @{ expression = '$word'; context = 'watch'; frameId = $frame.id }
    } else {
        @{ expression = '$word + " world"'; context = 'repl'; frameId = $frame.id }
    }
    $expected = if ($WatchVariable) { 'hello' } else { 'hello world' }
    $evaluation = [Diagnostics.Stopwatch]::StartNew()
    $result = Invoke-DapRequest $connection 6 evaluate $inspection
    $evaluationMs = $evaluation.Elapsed.TotalMilliseconds
    if ($result.body.result -cne $expected -and
        (-not $WatchVariable -or $result.body.result -cne '"hello"')) {
        throw "The debugger did not return the expected stopped-frame value. Received: $($result.body.result | ConvertTo-Json -Compress)"
    }
    $null = Invoke-DapRequest $connection 7 continue @{ threadId = 1 }
    $null = Wait-DapEvent $connection terminated
    $null = Invoke-DapRequest $connection 8 disconnect
    return @{ HandshakeMs = $initialized; FirstStopMs = $firstStop; EvaluationMs = $evaluationMs }
}

function Send-OutlineRequest($Stream, $Id, $Document) {
    Send-FramedMessage $Stream @{
        jsonrpc = '2.0'; id = $Id; method = 'textDocument/documentSymbol'; params = @{ textDocument = $Document }
    }
}

function Assert-Outline($Response, [string] $Name) {
    if (-not $Response.Contains('result') -or @($Response.result).Count -ne 128 -or
        $Response.result[0].name -cne $Name) {
        throw "Outline response $($Response.id) did not contain 128 functions starting with $Name."
    }
}

function Open-EditBurstDocument($InputStream, $OutputStream, $CancellationToken) {
    $uri = 'untitled:PowerShellEditBurst.ps1'
    $name = 'Get-Edited000'
    $functions = foreach ($index in 1..127) { "function Get-BurstCompanion$index {}" }
    $text = "function $name {}`n" + ($functions -join "`n")
    $document = @{ uri = $uri }
    Send-FramedMessage $InputStream @{
        jsonrpc = '2.0'; method = 'textDocument/didOpen'; params = @{
            textDocument = @{ uri = $uri; languageId = 'powershell'; version = 1; text = $text }
        }
    }
    Send-OutlineRequest $InputStream 2 $document
    Assert-Outline (Read-LspResponse $OutputStream 2 $CancellationToken) $name
    return $document
}

function Send-OutlineEdits($Stream, $Document, [int] $First, [int] $Last) {
    $range = @{ start = @{ line = 0; character = 9 }; end = @{ line = 0; character = 9 + 'Get-Edited000'.Length } }
    for ($index = $First; $index -le $Last; $index++) {
        $name = 'Get-Edited{0:000}' -f $index
        Send-FramedMessage $Stream @{
            jsonrpc = '2.0'; method = 'textDocument/didChange'; params = @{
                textDocument = @{ uri = $Document.uri; version = $index + 1 }
                contentChanges = @(@{ range = $range; text = $name })
            }
        }
    }
    return $name
}

function Measure-EditBurst($InputStream, $OutputStream, $CancellationToken, [int] $Size) {
    $document = Open-EditBurstDocument $InputStream $OutputStream $CancellationToken
    $editClock = [Diagnostics.Stopwatch]::StartNew()
    $name = Send-OutlineEdits $InputStream $document 1 $Size
    $lastEdit = $editClock.Elapsed.TotalMilliseconds
    Send-OutlineRequest $InputStream 3 $document
    $outline = Read-LspResponse $OutputStream 3 $CancellationToken
    $elapsed = $editClock.Elapsed.TotalMilliseconds
    Assert-Outline $outline $name
    return @{ TotalMs = $elapsed; AfterLastEditMs = $elapsed - $lastEdit }
}

function Read-LinuxProcessStat([int] $ProcessId) {
    $stat = [IO.File]::ReadAllText("/proc/$ProcessId/stat")
    # comm is parenthesized and may contain spaces and closing parentheses.
    $fields = $stat.Substring($stat.LastIndexOf(')') + 2).Split(' ')
    if ($fields.Length -lt 20 -or $fields[0] -in 'Z', 'X') {
        throw "Process $ProcessId has exited or returned an invalid stat record."
    }
    return @{ Parent = [int] $fields[1]; Start = [long] $fields[19]; Ticks = [long] $fields[11] + [long] $fields[12] }
}

function Get-LinuxScopePath([int] $ProcessId, [string] $Unit) {
    $membership = [IO.File]::ReadAllText("/proc/$ProcessId/cgroup")
    if ($membership -notmatch '(?m)^0::(/[^\r\n]+)$' -or
        -not $Matches[1].EndsWith("/$Unit", [StringComparison]::Ordinal)) {
        throw "The server is not running in its private cgroup v2 scope $Unit."
    }
    $path = "/sys/fs/cgroup$($Matches[1])"
    if (-not [IO.File]::Exists("$path/memory.peak")) {
        throw 'The benchmark scope does not expose memory.peak; enable the cgroup v2 memory controller for user scopes.'
    }
    return $path
}

function Read-LinuxTreeSample([int] $RootId, [long] $RootStart, [Diagnostics.Stopwatch] $Clock, [string] $ScopePath) {
    try {
        $time = $Clock.Elapsed.TotalMilliseconds
        $pending = [Collections.Generic.Queue[hashtable]]::new()
        $pending.Enqueue(@{ Id = $RootId; Parent = $PID })
        $members = @{}
        $pss = $ticks = [long] 0
        while ($pending.Count) {
            $item = $pending.Dequeue()
            $processId = $item.Id
            $stat = Read-LinuxProcessStat $processId
            if ($stat.Parent -ne $item.Parent -or ($processId -eq $RootId -and $stat.Start -ne $RootStart)) {
                throw "Process $processId changed identity or parent while sampling."
            }
            if ($members.ContainsKey($processId)) { continue }
            $members[$processId] = $stat

            $rollup = [IO.File]::ReadAllText("/proc/$processId/smaps_rollup")
            if ($rollup -notmatch '(?m)^Pss:[ \t]+([0-9]+)[ \t]+kB$') {
                throw "Process $processId has no Pss field in smaps_rollup."
            }
            $pss += [long] $Matches[1]
            $ticks += $stat.Ticks
            foreach ($taskDirectory in [IO.Directory]::EnumerateDirectories("/proc/$processId/task")) {
                $children = [IO.File]::ReadAllText("$taskDirectory/children")
                foreach ($childId in ($children.Trim() -split '\s+')) {
                    if ($childId) { $pending.Enqueue(@{ Id = [int] $childId; Parent = $processId }) }
                }
            }
        }
        foreach ($processId in $members.Keys) {
            $stat = Read-LinuxProcessStat $processId
            if ($stat.Start -ne $members[$processId].Start -or $stat.Parent -ne $members[$processId].Parent) {
                throw "Process $processId changed identity or parent while sampling."
            }
        }
        if ($ScopePath) {
            $scopeMembers = [int[]] [IO.File]::ReadAllLines("$ScopePath/cgroup.procs")
            if ((($scopeMembers | Sort-Object -Unique) -join ',') -cne (($members.Keys | Sort-Object) -join ',')) {
                throw 'The benchmark cgroup does not contain exactly the server process tree. If the launcher moves PowerShell to another cgroup, pass a direct executable with -PowerShellPath.'
            }
        }
        return @{
            Time = $time; Ticks = $ticks; PssKiB = $pss
            Tree = (($members.Keys | Sort-Object | ForEach-Object { "${_}:$($members[$_].Start)" }) -join ',')
            ProcessCount = $members.Count
        }
    }
    catch {
        throw "Linux resource sample failed for server $RootId (requires readable Linux procfs stat, task children and smaps_rollup): $_"
    }
}

function Get-NearestRank([double[]] $Values, [double] $Quantile) {
    [array]::Sort($Values)
    return $Values[[math]::Ceiling($Values.Length * $Quantile) - 1]
}

function Measure-LinuxResourcePhase([string] $Name, $Process, [long] $RootStart, [int] $Slots,
    $InputStream, $OutputStream, $CancellationToken, $Document, [string] $ScopePath) {
    $intervalMs = 100
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $first = Read-LinuxTreeSample $Process.Id $RootStart $clock $ScopePath
    if ($Name -ne 'Initialized idle' -and $first.ProcessCount -lt 2) {
        throw "Expected a static worker descendant for the $Name phase."
    }

    $pss = [Collections.Generic.List[double]]::new()
    $pss.Add($first.PssKiB)
    $outlineTimes = [Collections.Generic.List[double]]::new()
    for ($index = 1; $index -le $Slots; $index++) {
        if ($Document) {
            $requestId = $index + 2
            $editClock = [Diagnostics.Stopwatch]::StartNew()
            $nameAfterEdit = Send-OutlineEdits $InputStream $Document $index $index
            Send-OutlineRequest $InputStream $requestId $Document
            Assert-Outline (Read-LspResponse $OutputStream $requestId $CancellationToken) $nameAfterEdit
            $outlineTimes.Add($editClock.Elapsed.TotalMilliseconds)
        }
        $remaining = $first.Time + $index * $intervalMs - $clock.Elapsed.TotalMilliseconds
        if ($remaining -gt 0) { Start-Sleep -Duration ([TimeSpan]::FromMilliseconds($remaining)) }
        $last = Read-LinuxTreeSample $Process.Id $RootStart $clock $ScopePath
        if ($last.Tree -cne $first.Tree) {
            throw "Linux resource tree changed during $Name; cannot account for departed processes or compare these snapshots."
        }
        $pss.Add($last.PssKiB)
    }
    $cpuTicks = $last.Ticks - $first.Ticks
    if ($cpuTicks -lt 0) { throw "Linux resource CPU counters moved backwards during $Name." }
    $wallMs = $last.Time - $first.Time
    $cpuMs = $cpuTicks * 1000 / $linuxClockTicks
    return @{
        Phase = $Name; WallMilliseconds = $wallMs; CpuMilliseconds = $cpuMs; CpuPercentOfOneCore = 100 * $cpuMs / $wallMs
        ProcessCount = $first.ProcessCount; PssSamples = $pss.Count; SteadyPssKiB = Get-NearestRank $pss.ToArray() 0.5
        SampledPeakPssKiB = ($pss | Measure-Object -Maximum).Maximum; EditOutlineMilliseconds = $outlineTimes.ToArray()
    }
}

function Assert-RequestError($Response, $Id, [int] $Code) {
    if ($Response.id -cne $Id -or (($Response.id -is [string]) -xor ($Id -is [string])) -or
        $Response.Contains('result') -or -not $Response.Contains('error') -or $Response.error.code -ne $Code) {
        $actual = if ($Response.Contains('error')) { $Response.error | ConvertTo-Json -Compress } else { 'a result' }
        throw "Expected request $Id to fail with $Code; got response $($Response.id) with $actual."
    }
}

function Wait-WorkerReplyHeld($Gate, [byte] $Index, $CancellationToken) {
    $mark = [byte[]]::new(1)
    $null = $Gate.ReadExactlyAsync($mark, $CancellationToken).AsTask().GetAwaiter().GetResult()
    if ($mark[0] -ne $Index) { throw "Expected worker reply $Index to be held; got $($mark[0])." }
}

function Measure-OutlineCancellation($InputStream, $OutputStream, $CancellationToken, $Gate, $Document,
    $Id, [int] $RecoveryId, [int] $Edit) {
    $name = Send-OutlineEdits $InputStream $Document $Edit $Edit
    Send-OutlineRequest $InputStream $Id $Document
    Wait-WorkerReplyHeld $Gate ($Edit + 1) $CancellationToken

    $clock = [Diagnostics.Stopwatch]::StartNew()
    Send-FramedMessage $InputStream @{ jsonrpc = '2.0'; method = '$/cancelRequest'; params = @{ id = $Id } }
    $reply = Read-LspReply $OutputStream $CancellationToken
    $elapsed = $clock.Elapsed.TotalMilliseconds
    Assert-RequestError $reply $Id -32800

    # A second consumer of the same snapshot must still succeed after the shared analysis is released.
    Send-OutlineRequest $InputStream $RecoveryId $Document
    $Gate.WriteByte(1)
    $outline = Read-LspReply $OutputStream $CancellationToken
    if ($outline.id -ne $RecoveryId) { throw "Expected recovery response $RecoveryId; got $($outline.id)." }
    Assert-Outline $outline $name
    return $elapsed
}

function Measure-ObsoleteWork($InputStream, $OutputStream, $CancellationToken, $Listener, [int] $Size) {
    $document = Open-EditBurstDocument $InputStream $OutputStream $CancellationToken
    $gateClient = $Listener.AcceptTcpClientAsync($CancellationToken).AsTask().GetAwaiter().GetResult()
    try {
        $gateClient.NoDelay = $true
        $gate = $gateClient.GetStream()
        $numericMs = Measure-OutlineCancellation $InputStream $OutputStream $CancellationToken $gate $document 3 4 1
        $stringMs = Measure-OutlineCancellation $InputStream $OutputStream $CancellationToken $gate $document '3' 5 2
        $null = Send-OutlineEdits $InputStream $document 3 3
        Send-OutlineRequest $InputStream 6 $document
        Wait-WorkerReplyHeld $gate 4 $CancellationToken

        # This pending search acknowledges the edit with ContentModified before the obsolete reply is released.
        Send-FramedMessage $InputStream @{
            jsonrpc = '2.0'; id = 7; method = 'workspace/symbol'; params = @{ query = 'Get-Edited003' }
        }
        $name = Send-OutlineEdits $InputStream $document 4 ($Size + 3)
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Assert-RequestError (Read-LspReply $OutputStream $CancellationToken) 7 -32801
        Send-OutlineRequest $InputStream 8 $document
        $gate.WriteByte(1)

        $recoveryMs = $null
        $replies = @{}
        foreach ($index in 1..2) {
            $reply = Read-LspReply $OutputStream $CancellationToken
            if ($reply.id -eq 8) { $recoveryMs = $clock.Elapsed.TotalMilliseconds }
            if ($reply.id -notin 6, 8 -or $replies.ContainsKey([int] $reply.id)) {
                throw "Unexpected or duplicate response $($reply.id) after releasing the obsolete reply."
            }
            $replies[[int] $reply.id] = $reply
        }
        Assert-RequestError $replies[6] 6 -32801
        Assert-Outline $replies[8] $name
        return @{ NumericCancelMs = $numericMs; StringCancelMs = $stringMs; RecoveryMs = $recoveryMs }
    }
    finally {
        $gateClient.Dispose()
    }
}

function Measure-Server([string] $Executable, [string[]] $ArgumentList, [string] $WorkspaceUri,
    [string] $DebugScript, [int] $BurstSize, [string] $WorkerGate, [int] $LinuxResourceRounds,
    [switch] $PsesDebugAdapter, [switch] $WatchVariable) {
    $scopeUnit = if ($CgroupPeak) { "powlsp-peak-$([guid]::NewGuid().ToString('N')).scope" }
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    if ($scopeUnit) {
        $start.FileName = $systemdRun
        foreach ($argument in '--user', '--scope', '--quiet', '--property=MemoryAccounting=yes', "--unit=$scopeUnit", '--', $Executable) {
            $start.ArgumentList.Add($argument)
        }
    }
    foreach ($argument in $ArgumentList) { $start.ArgumentList.Add($argument) }
    $start.Environment['POWERSHELL_LSP_PWSH'] = $PowerShellPath

    $listener = $null
    if ($WorkerGate) {
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $listener.Start()
        $start.Environment['POWERSHELL_LSP_PWSH'] = $WorkerGate
        $start.Environment['POWERSHELL_LSP_BENCH_PWSH'] = $PowerShellPath
        $start.Environment['POWERSHELL_LSP_BENCH_GATE'] = [string] $listener.LocalEndpoint.Port
    }

    $process = $null
    $timeout = $null
    $stderr = $null
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $process = [Diagnostics.Process]::Start($start)
        $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(30 + $LinuxResourceRounds * 0.1))
        $stderr = $process.StandardError.ReadToEndAsync()
        if ($LinuxResourceRounds) { $rootStart = (Read-LinuxProcessStat $process.Id).Start }
        $inputStream = $process.StandardInput.BaseStream
        $outputStream = $process.StandardOutput.BaseStream
        if ($DebugScript) {
            $measurements = Measure-StandaloneDebug $inputStream $outputStream $timeout.Token $clock $DebugScript -WatchVariable:$WatchVariable
            # PSES keeps the debug host alive after disconnect; the harness disposes of it below.
            if (-not $PsesDebugAdapter -and -not $process.WaitForExit(5000)) {
                throw 'The debug adapter did not exit after disconnect.'
            }
            if ($process.HasExited -and $process.ExitCode -ne 0) {
                throw "Unexpected debug adapter exit code $($process.ExitCode)."
            }
            return $measurements
        }

        Send-FramedMessage $inputStream @{
            jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{
                processId = $PID; rootUri = if ($WorkspaceUri) { $WorkspaceUri } else { $null }; capabilities = @{
                    general = @{ positionEncodings = @('utf-16') }
                    textDocument = if ($WorkerGate -or $LinuxResourceRounds) { @{ diagnostic = @{} } } else { $null }
                }
                initializationOptions = @{ enableProfileLoading = $false }
            }
        }
        $response = Read-LspResponse $outputStream 1 $timeout.Token
        $elapsed = $clock.Elapsed.TotalMilliseconds
        if (-not $response.result.capabilities) { throw 'Initialize response has no capabilities.' }

        Send-FramedMessage $inputStream @{ jsonrpc = '2.0'; method = 'initialized'; params = @{} }
        $outlineElapsed = $null
        $totalElapsed = $null
        $shutdownId = 2
        $workspaceTimes = @()
        $editBurstTimes = $null
        $obsoleteTimes = $null
        $resourcePhases = $null
        $scopePeak = $null
        if ($LinuxResourceRounds) {
            $scopePath = if ($scopeUnit) { Get-LinuxScopePath $process.Id $scopeUnit }
            $resourcePhases = @(
                Measure-LinuxResourcePhase 'Initialized idle' $process $rootStart 10 -ScopePath $scopePath
                $document = Open-EditBurstDocument $inputStream $outputStream $timeout.Token
                Measure-LinuxResourcePhase 'Warm worker idle' $process $rootStart 10 -ScopePath $scopePath
                Measure-LinuxResourcePhase 'Sustained edit/outline' $process $rootStart $LinuxResourceRounds `
                    $inputStream $outputStream $timeout.Token $document -ScopePath $scopePath
            )
            if ($scopePath) {
                $current = [long] [IO.File]::ReadAllText("$scopePath/memory.current")
                $scopePeak = [long] [IO.File]::ReadAllText("$scopePath/memory.peak")
                if ($scopePeak -lt $current -or $scopePeak -le 0) { throw 'Invalid cgroup peak memory reading.' }
            }
            $shutdownId = $LinuxResourceRounds + 3
        } elseif ($WorkerGate) {
            $obsoleteTimes = Measure-ObsoleteWork $inputStream $outputStream $timeout.Token $listener $BurstSize
            $shutdownId = 9
        } elseif ($WorkspaceUri) {
            foreach ($id in 2, 3) {
                $queryClock = [Diagnostics.Stopwatch]::StartNew()
                Send-FramedMessage $inputStream @{
                    jsonrpc = '2.0'; id = $id; method = 'workspace/symbol'; params = @{ query = $workspaceQuery }
                }
                $symbols = (Read-LspResponse $outputStream $id $timeout.Token).result
                $workspaceTimes += $queryClock.Elapsed.TotalMilliseconds
                if (@($symbols).Count -ne 1 -or $symbols[0].name -cne $workspaceQuery -or
                    $symbols[0].location.uri -cne $workspaceTargetUri) {
                    throw 'Workspace search did not return the expected unopened file.'
                }
            }
            $shutdownId = 4
        } elseif ($BurstSize) {
            $editBurstTimes = Measure-EditBurst $inputStream $outputStream $timeout.Token $BurstSize
            $shutdownId = 4
        } elseif ($OutlineFixture) {
            $outlineClock = [Diagnostics.Stopwatch]::StartNew()
            Send-FramedMessage $inputStream @{
                jsonrpc = '2.0'; method = 'textDocument/didOpen'; params = @{
                    textDocument = @{ uri = $fixtureUri; languageId = 'powershell'; version = 1; text = $fixtureText }
                }
            }
            Send-FramedMessage $inputStream @{
                jsonrpc = '2.0'; id = 2; method = 'textDocument/documentSymbol'; params = @{
                    textDocument = @{ uri = $fixtureUri }
                }
            }
            $outline = Read-LspResponse $outputStream 2 $timeout.Token
            $outlineElapsed = $outlineClock.Elapsed.TotalMilliseconds
            $totalElapsed = $clock.Elapsed.TotalMilliseconds
            if (-not $outline.result) { throw 'Outline response did not contain symbols.' }
            $shutdownId = 3
        }
        Send-FramedMessage $inputStream @{ jsonrpc = '2.0'; id = $shutdownId; method = 'shutdown' }
        $shutdown = if ($WorkerGate) { Read-LspReply $outputStream $timeout.Token } else {
            Read-LspResponse $outputStream $shutdownId $timeout.Token
        }
        if ($shutdown.id -ne $shutdownId -or -not $shutdown.Contains('result')) {
            throw "Unexpected response $($shutdown.id) during shutdown."
        }
        if ($null -ne $shutdown.result) { throw 'Expected a null shutdown result.' }
        Send-FramedMessage $inputStream @{ jsonrpc = '2.0'; method = 'exit' }
        if (-not $process.WaitForExit(5000)) { throw 'The server did not exit after shutdown.' }
        if ($process.ExitCode -ne 0) { throw "Unexpected exit code $($process.ExitCode)." }
        return @{
            HandshakeMs = $elapsed; OutlineMs = $outlineElapsed; TotalOutlineMs = $totalElapsed
            WorkspaceMs = $workspaceTimes; EditBurstMs = $editBurstTimes; ObsoleteMs = $obsoleteTimes
            ResourcePhases = $resourcePhases; CgroupMemoryPeakBytes = $scopePeak
        }
    }
    finally {
        if ($null -ne $listener) { $listener.Stop() }
        if ($null -ne $process) {
            if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
            if ($null -ne $stderr) {
                $stderrText = $stderr.GetAwaiter().GetResult()
                if ($stderrText) { Write-Verbose $stderrText }
            }
            $process.Dispose()
        }
        if ($null -ne $timeout) { $timeout.Dispose() }
    }
}

function Get-ResourcePercentiles([double[]] $Values) {
    return [ordered] @{
        P50 = [math]::Round((Get-NearestRank $Values 0.50), 2)
        P95 = [math]::Round((Get-NearestRank $Values 0.95), 2)
    }
}

function Invoke-LinuxResourceBenchmark([string] $Executable) {
    if (-not $IsLinux -or -not (Test-Path -LiteralPath "/proc/$PID/smaps_rollup") -or
        -not (Test-Path -LiteralPath "/proc/$PID/task/$PID/children")) {
        throw '-LinuxResources requires Linux procfs with smaps_rollup and task children.'
    }
    $getconf = Get-Command getconf -CommandType Application -TotalCount 1 -ErrorAction Stop
    $linuxClockTicks = 0
    $clockTickOutput = & $getconf.Source CLK_TCK
    if ($LASTEXITCODE -ne 0 -or -not [int]::TryParse($clockTickOutput, [ref] $linuxClockTicks) -or $linuxClockTicks -le 0) {
        throw 'Could not determine Linux /proc CPU tick frequency (getconf CLK_TCK).'
    }
    if ($CgroupPeak) {
        $systemdRun = (Get-Command systemd-run -CommandType Application -TotalCount 1 -ErrorAction Stop).Source
    }
    $runs = for ($index = 1; $index -le $Iterations; $index++) {
        try {
            $run = Measure-Server $Executable @() -LinuxResourceRounds $ResourceRounds
            $sample = [ordered] @{ Run = $index; Phases = $run.ResourcePhases }
            if ($CgroupPeak) { $sample.CgroupMemoryPeakBytes = $run.CgroupMemoryPeakBytes }
            $sample
        }
        catch { throw "Linux resource iteration $index of $Iterations failed: $_" }
    }

    $summary = foreach ($phase in 'Initialized idle', 'Warm worker idle', 'Sustained edit/outline') {
        $samples = @(foreach ($run in $runs) { $run.Phases | Where-Object Phase -CEQ $phase })
        $latencies = @(foreach ($sample in $samples) { $sample.EditOutlineMilliseconds })
        [ordered] @{
            Phase = $phase; Runs = @($samples).Count; PssSamples = ($samples.PssSamples | Measure-Object -Sum).Sum
            ProcessCount = @($samples.ProcessCount | Sort-Object -Unique)
            WallMilliseconds = Get-ResourcePercentiles $samples.WallMilliseconds
            CpuMilliseconds = Get-ResourcePercentiles $samples.CpuMilliseconds
            CpuPercentOfOneCore = Get-ResourcePercentiles $samples.CpuPercentOfOneCore
            SteadyPssKiB = Get-ResourcePercentiles $samples.SteadyPssKiB
            SampledPeakPssKiB = Get-ResourcePercentiles $samples.SampledPeakPssKiB
            MaxSampledPssKiB = ($samples.SampledPeakPssKiB | Measure-Object -Maximum).Maximum
            VerifiedEdits = $latencies.Count
            EditOutlineMilliseconds = if ($latencies.Count) { Get-ResourcePercentiles $latencies }
        }
    }
    $report = [ordered] @{
        Scenario = 'Linux server-tree resource usage'
        ServerPath = $Executable; ServerSha256 = (Get-FileHash -LiteralPath $Executable -Algorithm SHA256).Hash
        PowerShellPath = $PowerShellPath; ClientPowerShellVersion = $PSVersionTable.PSVersion.ToString()
        OS = [Runtime.InteropServices.RuntimeInformation]::OSDescription
        ClockTicksPerSecond = $linuxClockTicks; TargetSampleIntervalMilliseconds = 100
        RoundsPerRun = $ResourceRounds; Summary = @($summary); Runs = @($runs)
    }
    if ($CgroupPeak) { $report.CgroupMemoryPeakBytes = Get-ResourcePercentiles $runs.CgroupMemoryPeakBytes }
    $report | ConvertTo-Json -Depth 8
}

function Write-SampleSummary([string] $Name, [string] $Scenario, [double[]] $Samples, [double] $Budget) {
    [array]::Sort($Samples)
    $p95 = $Samples[[math]::Ceiling($Samples.Length * 0.95) - 1]
    [pscustomobject] @{
        Server = $Name
        Scenario = $Scenario
        Samples = $Samples.Length
        P50Milliseconds = [math]::Round($Samples[[math]::Ceiling($Samples.Length * 0.50) - 1], 2)
        P95Milliseconds = [math]::Round($p95, 2)
    }
    if ($AssertBudget -and $Name -eq 'PowerShell LSP' -and $Budget -gt 0 -and $p95 -gt $Budget) {
        throw "$Scenario exceeded its p95 budget of $Budget ms: $([math]::Round($p95, 2)) ms."
    }
}

function Start-SharedSampleProcess([string] $Executable, [string[]] $Arguments, [hashtable] $Environment) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.Environment.Clear()
    foreach ($key in $Environment.Keys) { $start.Environment[$key] = $Environment[$key] }
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    return [Diagnostics.Process]::Start($start)
}

function Invoke-SharedSampleTmux([string[]] $Arguments) {
    $process = Start-SharedSampleProcess $tmux (@('-S', $tmuxSocket, '-f', '/dev/null') + $Arguments) $childEnvironment
    try {
        $output = $process.StandardOutput.ReadToEndAsync($timeout.Token).GetAwaiter().GetResult()
        $null = $process.WaitForExitAsync($timeout.Token).GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw "tmux $($Arguments[0]) failed with exit code $($process.ExitCode)." }
        return $output
    }
    finally {
        if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Wait-SharedSample([scriptblock] $Ready, [string] $Stage) {
    while (-not (& $Ready)) {
        if ($timeout.IsCancellationRequested) { throw "Timed out waiting for $Stage." }
        Start-Sleep -Milliseconds 20
    }
}

function Open-PsesSamplePipe([string] $Path) {
    if ([IO.Path]::GetDirectoryName($Path) -cne $scratch.FullName) {
        throw 'PSES did not report a pipe in the benchmark directory.'
    }
    $socket = [Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::Unix,
        [Net.Sockets.SocketType]::Stream, [Net.Sockets.ProtocolType]::Unspecified)
    try {
        $null = $socket.ConnectAsync([Net.Sockets.UnixDomainSocketEndPoint]::new($Path), $timeout.Token).AsTask().GetAwaiter().GetResult()
        return [Net.Sockets.NetworkStream]::new($socket, $true)
    }
    catch {
        $socket.Dispose()
        throw
    }
}

function Send-SharedSampleCommand([string] $Command) {
    $null = Invoke-SharedSampleTmux @('send-keys', '-l', '--', $Command)
    $null = Invoke-SharedSampleTmux @('send-keys', 'Enter')
}

function Measure-SharedTerminal([string] $Executable, [string] $PsesScript) {
    $scratch = [IO.Directory]::CreateTempSubdirectory('pow-share-')
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(30))
    $tmuxSocket = Join-Path $scratch.FullName 'tmux'
    $childEnvironment = @{ HOME = $HOME; PATH = $env:PATH; LANG = 'C.UTF-8'; TERM = 'xterm';
        TMPDIR = $scratch.FullName; POWERSHELL_LSP_PWSH = $PowerShellPath; POWERSHELL_TELEMETRY_OPTOUT = '1' }
    $lsp = $dap = $lspPipe = $dapPipe = $null
    try {
        $probeUri = [uri]::new((Join-Path $scratch.FullName 'probe.ps1')).AbsoluteUri
        $script = Join-Path $scratch.FullName 'breakpoint.ps1'
        $marker = Join-Path $scratch.FullName 'ready'
        $markerLiteral = $marker.Replace("'", "''")
        [IO.File]::WriteAllText($script, "`$word = `$global:BenchmarkSharedWord`n`$copy = `$word`n")
        $detailsPath = Join-Path $scratch.FullName 'session.json'
        $launch = @('new-session', '-d', '-x', '120', '-y', '24', '-c', $scratch.FullName,
            $PowerShellPath, '-NoLogo', '-NoProfile', '-NoExit')
        $clock = [Diagnostics.Stopwatch]::StartNew()
        if ($PsesScript) {
            $null = Invoke-SharedSampleTmux ($launch + @('-File', $PsesScript, '-EnableConsoleRepl',
                '-LogLevel', 'Error', '-LogPath', (Join-Path $scratch.FullName 'logs'), '-SessionDetailsPath', $detailsPath))
            Wait-SharedSample { [IO.File]::Exists($detailsPath) } 'PSES session details'
            $details = [IO.File]::ReadAllText($detailsPath) | ConvertFrom-Json -AsHashtable
            if ($details.status -ne 'started') { throw 'PSES did not start its language and debug services.' }
            $lspPipe = Open-PsesSamplePipe $details.languageServicePipeName
            $lspInput = $lspOutput = $lspPipe
        } else {
            $pipe = 'pow-lsp-' + [guid]::NewGuid().ToString('N')
            $secret = [guid]::NewGuid().ToString('N')
            $debugPipe = 'pow-lsp-dap-' + [guid]::NewGuid().ToString('N')
            $childEnvironment.POWERSHELL_LSP_SESSION_PIPE = $pipe
            $childEnvironment.POWERSHELL_LSP_SESSION_SECRET = $secret
            $module = Join-Path (Split-Path -LiteralPath $Executable) 'module/Start-TerminalSession.ps1'
            $null = Invoke-SharedSampleTmux ($launch + @('-CustomPipeName', $debugPipe, '-File', $module))
            $childEnvironment.Remove('POWERSHELL_LSP_SESSION_PIPE')
            $childEnvironment.Remove('POWERSHELL_LSP_SESSION_SECRET')
            $lsp = Start-SharedSampleProcess $Executable @() $childEnvironment
            $lspInput = $lsp.StandardInput.BaseStream
            $lspOutput = $lsp.StandardOutput.BaseStream
        }
        Send-FramedMessage $lspInput @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{
            processId = $PID; rootUri = $null; capabilities = @{}; initializationOptions = @{ enableProfileLoading = $false }
        } }
        $null = Read-LspResponse $lspOutput 1 $timeout.Token
        Send-FramedMessage $lspInput @{ jsonrpc = '2.0'; method = 'initialized'; params = @{} }
        if (-not $PsesScript) {
            Send-FramedMessage $lspInput @{ jsonrpc = '2.0'; method = 'powershell/setCompletionSession'; params = @{
                pipeName = $pipe; secret = $secret
            } }
        }

        Wait-SharedSample { (Invoke-SharedSampleTmux @('capture-pane', '-p')).Contains("PS $($scratch.FullName)>") } 'the terminal prompt'
        Send-SharedSampleCommand "`$global:BenchmarkSharedWord = 'from terminal'; [IO.File]::WriteAllText('$markerLiteral', 'ready')"
        Wait-SharedSample { [IO.File]::Exists($marker) } 'a command to execute in the terminal'
        $ready = $clock.Elapsed.TotalMilliseconds
        $prefix = '$BenchmarkSharedW'
        Send-FramedMessage $lspInput @{ jsonrpc = '2.0'; method = 'textDocument/didOpen'; params = @{ textDocument = @{
            uri = $probeUri; languageId = 'powershell'; version = 1; text = $prefix
        } } }
        Send-FramedMessage $lspInput @{ jsonrpc = '2.0'; id = 2; method = 'textDocument/documentSymbol'; params = @{
            textDocument = @{ uri = $probeUri }
        } }
        $null = Read-LspResponse $lspOutput 2 $timeout.Token
        $clock.Restart()
        Send-FramedMessage $lspInput @{ jsonrpc = '2.0'; id = 3; method = 'textDocument/completion'; params = @{
            textDocument = @{ uri = $probeUri }; position = @{ line = 0; character = $prefix.Length }
        } }
        $result = (Read-LspResponse $lspOutput 3 $timeout.Token).result
        $completion = $clock.Elapsed.TotalMilliseconds
        $items = if ($result -is [Collections.IDictionary]) { $result.items } else { $result }
        if (-not ($items | Where-Object { $_.label.TrimStart('$') -ceq 'BenchmarkSharedWord' })) {
            throw 'The completion did not include the variable defined in the terminal.'
        }

        $clock.Restart()
        if ($PsesScript) {
            $dapPipe = Open-PsesSamplePipe $details.debugServicePipeName
            $dapInput = $dapOutput = $dapPipe
        } else {
            $childEnvironment.POWERSHELL_LSP_DAP_PIPE = $debugPipe
            $dap = Start-SharedSampleProcess $Executable @('dap') $childEnvironment
            $dapInput = $dap.StandardInput.BaseStream
            $dapOutput = $dap.StandardOutput.BaseStream
        }
        $connection = @{ Input = $dapInput; Output = $dapOutput; CancellationToken = $timeout.Token
            Events = [Collections.Generic.Queue[hashtable]]::new() }
        $null = Invoke-DapRequest $connection 1 initialize @{
            adapterID = 'PowerShell'; linesStartAt1 = $true; columnsStartAt1 = $true; pathFormat = 'path'
        }
        if ($PsesScript) {
            # PSES opens an interactive debugging session when launch has no script.
            $null = Invoke-DapRequest $connection 2 launch @{ script = ''; cwd = $scratch.FullName }
        } else {
            $null = Invoke-DapRequest $connection 2 attach
        }
        $null = Wait-DapEvent $connection initialized
        $points = Invoke-DapRequest $connection 3 setBreakpoints @{ source = @{ path = $script }; breakpoints = @(@{ line = 2 }) }
        if (-not $points.body.breakpoints[0].verified) { throw 'The shared benchmark breakpoint was not verified.' }
        $null = Invoke-DapRequest $connection 4 configurationDone
        $configured = $clock.Elapsed.TotalMilliseconds
        $clock.Restart()
        Send-SharedSampleCommand "& '$($script.Replace("'", "''"))'"
        $stop = Wait-DapEvent $connection stopped
        $firstStop = $clock.Elapsed.TotalMilliseconds
        if ($stop.body.reason -ne 'breakpoint') { throw 'Expected a breakpoint in the terminal.' }
        $thread = $stop.body.threadId
        $frame = (Invoke-DapRequest $connection 5 stackTrace @{ threadId = $thread }).body.stackFrames[0]
        if ($frame.source.path -cne $script -or $frame.line -ne 2) { throw 'The shared debugger stopped at the wrong line.' }
        $clock.Restart()
        $watch = (Invoke-DapRequest $connection 6 evaluate @{
            expression = '$word'; context = 'watch'; frameId = $frame.id
        }).body.result
        $watchMs = $clock.Elapsed.TotalMilliseconds
        if ($watch -cnotin 'from terminal', '"from terminal"') { throw 'Watch did not see the terminal value.' }
        return @{ ReadyMs = $ready; CompletionMs = $completion; ConfigureMs = $configured; StopMs = $firstStop; WatchMs = $watchMs }
    }
    finally {
        foreach ($stream in $dapPipe, $lspPipe) { if ($stream) { $stream.Dispose() } }
        foreach ($process in $dap, $lsp) {
            if ($process) {
                if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
                $process.Dispose()
            }
        }
        $timeout.Dispose()
        $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(5))
        try {
            if ([IO.File]::Exists($tmuxSocket)) { $null = Invoke-SharedSampleTmux @('kill-server') }
        }
        finally {
            $timeout.Dispose()
            $scratch.Delete($true)
        }
    }
}

function Invoke-ObsoleteWorkBenchmark([string] $Executable, [int] $Size) {
    if (-not $IsLinux -or -not (Get-Command python3 -CommandType Application -ErrorAction SilentlyContinue)) {
        throw '-ObsoleteWork requires Linux and python3 for the static worker reply gate.'
    }

    $gateDirectory = Join-Path $PSScriptRoot "../artifacts/obsolete-work/gate-$([guid]::NewGuid().ToString('N'))"
    $null = [IO.Directory]::CreateDirectory($gateDirectory, 'UserRead, UserWrite, UserExecute')
    $workerGate = Join-Path $gateDirectory 'worker-gate'
    try {
        # Forward all real MessagePack replies unchanged, holding only the replies under test.
        [IO.File]::WriteAllText($workerGate, @'
#!/usr/bin/env python3
import os
import socket
import subprocess
import sys

with socket.create_connection(("127.0.0.1", int(os.environ["POWERSHELL_LSP_BENCH_GATE"]))) as control:
    control.settimeout(15)
    with subprocess.Popen([os.environ["POWERSHELL_LSP_BENCH_PWSH"], *sys.argv[1:]], stdout=subprocess.PIPE) as worker:
        index = 0
        while True:
            header = worker.stdout.read(4)
            if not header:
                break
            length = int.from_bytes(header, "big")
            if len(header) != 4 or not 1 <= length <= 8 * 1024 * 1024:
                raise ValueError("Invalid static worker frame header")
            payload = worker.stdout.read(length)
            if len(payload) != length:
                raise EOFError("Incomplete static worker frame")
            index += 1
            if index in (2, 3, 4):
                control.sendall(bytes([index]))
                if control.recv(1) != b"\x01":
                    raise EOFError("Static worker reply gate closed before release")
            sys.stdout.buffer.write(header + payload)
            sys.stdout.buffer.flush()
        sys.exit(worker.wait())
'@)
        [IO.File]::SetUnixFileMode($workerGate, 'UserRead, UserWrite, UserExecute')
        $null = Measure-Server $Executable @() -BurstSize $Size -WorkerGate $workerGate
        $samples = for ($i = 0; $i -lt $Iterations; $i++) {
            Measure-Server $Executable @() -BurstSize $Size -WorkerGate $workerGate
        }
        Write-SampleSummary 'PowerShell LSP' 'Warm worker, held outline reply: cancel notification to RequestCancelled (numeric ID)' (
            $samples | ForEach-Object { $_.ObsoleteMs.NumericCancelMs })
        Write-SampleSummary 'PowerShell LSP' 'Warm worker, held outline reply: cancel notification to RequestCancelled (string ID)' (
            $samples | ForEach-Object { $_.ObsoleteMs.StringCancelMs })
        Write-SampleSummary 'PowerShell LSP' "Warm worker, gated obsolete reply: last edit to current outline ($Size incremental edits; includes edit acknowledgement and reply release)" (
            $samples | ForEach-Object { $_.ObsoleteMs.RecoveryMs })
    }
    finally {
        Remove-Item -LiteralPath $gateDirectory -Recurse -Force
    }
}

$referenceOutline = Join-Path $PSScriptRoot '../tests/fixtures/benchmark.ps1'
$server = (Resolve-Path -LiteralPath $ServerPath).Path
if ($LinuxResources) {
    if ($ObsoleteWork -or $PsesStartScript -or $OutlineFixture -or $WorkspaceFiles -or $EditBurstSize -or
        $StandaloneDebug -or $SharedTerminal -or $AssertBudget) {
        throw '-LinuxResources is a standalone scenario; combine it only with -CgroupPeak, -Iterations, -ResourceRounds or -PowerShellPath.'
    }
    Invoke-LinuxResourceBenchmark $server
    return
}
if ($PSBoundParameters.ContainsKey('ResourceRounds')) { throw '-ResourceRounds requires -LinuxResources.' }
if ($CgroupPeak) { throw '-CgroupPeak requires -LinuxResources.' }
if ($ObsoleteWork) {
    if ($PsesStartScript -or $OutlineFixture -or $WorkspaceFiles -or $StandaloneDebug -or $SharedTerminal -or $AssertBudget) {
        throw '-ObsoleteWork is a standalone scenario; combine it only with -Iterations or -EditBurstSize.'
    }
    Invoke-ObsoleteWorkBenchmark $server $(if ($EditBurstSize) { $EditBurstSize } else { 16 })
    return
}
if ($SharedTerminal) {
    if (-not $IsLinux -or -not $PsesStartScript -or $OutlineFixture -or $WorkspaceFiles -or
        $StandaloneDebug -or $AssertBudget -or $EditBurstSize) {
        throw '-SharedTerminal requires Linux and -PsesStartScript and cannot be combined with other scenarios.'
    }
    $tmux = (Get-Command tmux -CommandType Application -TotalCount 1).Source
    $pses = (Resolve-Path -LiteralPath $PsesStartScript).Path
    $names = 'PowerShell LSP', 'PSES'
    $samples = @{}
    foreach ($name in $names) {
        $samples[$name] = [Collections.Generic.List[hashtable]]::new()
        Write-Verbose "Warming up $name shared terminal."
        $null = Measure-SharedTerminal $server $(if ($name -eq 'PSES') { $pses })
    }
    for ($i = 0; $i -lt $Iterations; $i++) {
        foreach ($offset in 0, 1) {
            $name = $names[($i + $offset) % 2]
            $samples[$name].Add((Measure-SharedTerminal $server $(if ($name -eq 'PSES') { $pses })))
        }
    }
    foreach ($name in $names) {
        $sample = $samples[$name]
        Write-SampleSummary $name 'Fresh shared terminal and language server to first command marker' $sample.ReadyMs
        Write-SampleSummary $name 'First idle completion of a terminal-defined variable after a warm outline (request only)' $sample.CompletionMs
        Write-SampleSummary $name 'Debugger start to configurationDone' $sample.ConfigureMs
        Write-SampleSummary $name 'Terminal dispatch to first breakpoint stop' $sample.StopMs
        Write-SampleSummary $name 'First stopped-frame Watch of the terminal value' $sample.WatchMs
    }
    return
}
if ($AssertBudget -and ($Iterations -lt 20 -or $WorkspaceFiles -ne 64 -or -not $OutlineFixture -or
    (Resolve-Path -LiteralPath $OutlineFixture).Path -ne (Resolve-Path -LiteralPath $referenceOutline).Path)) {
    throw '-AssertBudget requires at least 20 iterations, -WorkspaceFiles 64, and the repository benchmark outline fixture.'
}
if ($OutlineFixture) {
    $fixture = (Resolve-Path -LiteralPath $OutlineFixture).Path
    $fixtureUri = [uri]::new($fixture).AbsoluteUri
    $fixtureText = Get-Content -LiteralPath $fixture -Raw
}
$targets = [ordered] @{ 'PowerShell LSP' = @{ Executable = $server; Arguments = @() } }
$psesScratch = $null
$workspace = $null
try {
    if ($PsesStartScript) {
        $pses = (Resolve-Path -LiteralPath $PsesStartScript).Path
        $psesScratch = [IO.Directory]::CreateTempSubdirectory('powershell-lsp-pses-')
        $targets['PSES'] = @{
            Executable = $PowerShellPath
            Arguments = @(
                '-NoLogo', '-NoProfile', '-NonInteractive', '-File', $pses, '-Stdio', '-LogLevel', 'Error',
                '-LogPath', (Join-Path $psesScratch.FullName 'logs'),
                '-SessionDetailsPath', (Join-Path $psesScratch.FullName 'session.json')
            )
        }
    }

    foreach ($target in $targets.GetEnumerator()) {
        $null = Measure-Server $target.Value.Executable $target.Value.Arguments
        $samples = for ($i = 0; $i -lt $Iterations; $i++) {
            Measure-Server $target.Value.Executable $target.Value.Arguments
        }
        Write-SampleSummary $target.Key 'Fresh process, warm filesystem, no workspace: start to initialize' $samples.HandshakeMs 25
        if ($OutlineFixture) {
            Write-SampleSummary $target.Key 'Fresh document: didOpen to first nonempty function outline' $samples.OutlineMs
            Write-SampleSummary $target.Key 'Fresh process: start to first nonempty function outline' $samples.TotalOutlineMs 900
        }
    }

    if ($WorkspaceFiles) {
        $workspace = [IO.Directory]::CreateTempSubdirectory('powershell-lsp-benchmark-')
        $workspaceUri = [uri]::new($workspace.FullName).AbsoluteUri
        $workspaceQuery = 'Get-WorkspaceBenchmarkTarget'
        for ($i = 1; $i -le $WorkspaceFiles; $i++) {
            $path = Join-Path $workspace.FullName "workspace-$i.ps1"
            $functions = foreach ($j in 1..10) { "function Get-BenchmarkItem$i-$j {}" }
            if ($i -eq $WorkspaceFiles) {
                $functions += "function $workspaceQuery {}"
                $workspaceTargetUri = [uri]::new($path).AbsoluteUri
            }
            [IO.File]::WriteAllLines($path, $functions)
        }
        $null = Measure-Server $server @() $workspaceUri
        $samples = for ($i = 0; $i -lt $Iterations; $i++) {
            Measure-Server $server @() $workspaceUri
        }
        Write-SampleSummary 'PowerShell LSP' "First workspace search (cold index, $WorkspaceFiles files)" (
            $samples | ForEach-Object { $_.WorkspaceMs[0] }) 900
        Write-SampleSummary 'PowerShell LSP' "Repeated workspace search (warm index, $WorkspaceFiles files)" (
            $samples | ForEach-Object { $_.WorkspaceMs[1] }) 2
    }

    if ($StandaloneDebug) {
        $debugScript = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../editors/vscode/test/fixtures/debug.ps1')).Path
        $compareDebugAdapters = [bool] $PsesStartScript
        $debugTargets = [ordered] @{ 'PowerShell LSP' = @{ Executable = $server; ArgumentList = @('dap') } }
        if ($PsesStartScript) {
            $debugTargets['PSES'] = @{
                Executable = $PowerShellPath; ArgumentList = $targets['PSES'].Arguments + @('-DebugServiceOnly'); PsesDebugAdapter = $true
            }
        }
        $names = @($debugTargets.Keys)
        $debugSamples = @{}
        foreach ($name in $names) {
            $target = $debugTargets[$name]
            $debugSamples[$name] = [Collections.Generic.List[hashtable]]::new()
            $null = Measure-Server @target -DebugScript $debugScript -WatchVariable:$compareDebugAdapters
        }
        for ($i = 0; $i -lt $Iterations; $i++) {
            for ($offset = 0; $offset -lt $names.Count; $offset++) {
                $name = $names[($i + $offset) % $names.Count]
                $target = $debugTargets[$name]
                $debugSamples[$name].Add((Measure-Server @target -DebugScript $debugScript -WatchVariable:$compareDebugAdapters))
            }
        }
        foreach ($name in $names) {
            $samples = $debugSamples[$name]
            Write-SampleSummary $name 'Standalone debug adapter: start to initialize' $samples.HandshakeMs
            Write-SampleSummary $name 'Standalone debug adapter: start to first breakpoint' $samples.FirstStopMs
            $evaluationKind = if ($compareDebugAdapters) { 'variable inspection' } else { 'expression evaluation' }
            Write-SampleSummary $name "Standalone debug adapter: first stopped-frame $evaluationKind" $samples.EvaluationMs
        }
    }

    if ($EditBurstSize) {
        $null = Measure-Server $server @() -BurstSize $EditBurstSize
        $samples = for ($i = 0; $i -lt $Iterations; $i++) {
            Measure-Server $server @() -BurstSize $EditBurstSize
        }
        Write-SampleSummary 'PowerShell LSP' "First edit to current outline ($EditBurstSize incremental edits, 128 functions)" (
            $samples | ForEach-Object { $_.EditBurstMs.TotalMs })
        Write-SampleSummary 'PowerShell LSP' "Last edit to current outline ($EditBurstSize incremental edits, 128 functions)" (
            $samples | ForEach-Object { $_.EditBurstMs.AfterLastEditMs })
    }
}
finally {
    if ($null -ne $psesScratch) {
        $psesScratch.Delete($true)
    }
    if ($null -ne $workspace) {
        foreach ($file in $workspace.EnumerateFiles()) { $file.Delete() }
        $workspace.Delete()
    }
}
