$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$branch = & git -C $root branch --show-current
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) { throw 'Active branch unavailable.' }
$output = if ($branch -eq 'main') { 'Debug' } else { ($branch -replace '/', '-') + '\Debug' }
$app = Join-Path $root "bin\$output\FTX1Control.exe"
$marker = Join-Path (Split-Path $app) '.ftx1-branch'
if (-not (Test-Path -LiteralPath $app -PathType Leaf) -or
    -not (Test-Path -LiteralPath $marker) -or (Get-Content -LiteralPath $marker -Raw).Trim() -ne $branch) {
    throw 'Application output does not match the active branch.'
}
$library = (Resolve-Path (Join-Path $root 'Interop\OmniRig-independent.tlb')).Path
& (Join-Path $PSScriptRoot 'RunAppHost.ps1') -IndependentTypeLibrary $library

function Start-Probe([string] $executable, [string] $arguments) {
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $executable
    $info.Arguments = $arguments
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.CreateNoWindow = $true
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $info
    if (-not $process.Start()) { throw "Cannot start $executable." }
    return $process
}
function Read-Line($process) {
    $line = $process.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(60000)) { throw "Timed out waiting for PID $($process.Id)." }
    if ($null -eq $line.Result) {
        throw "PID $($process.Id) ended: $($process.StandardError.ReadToEnd())"
    }
    return $line.Result
}
function Read-Observations($server) {
    $server.StandardInput.WriteLine('PIDRESULTS')
    $line = Read-Line $server
    if (-not $line.StartsWith('PIDRESULTS ')) { throw "Unexpected server response: $line" }
    return ($line.Substring(11) | ConvertFrom-Json)
}

$settings = Join-Path $PSScriptRoot ('obj\PidProbe-' + [Guid]::NewGuid().ToString('N'))
$mutex = New-Object System.Threading.Mutex($false, 'Local\FTX1Control-AppHostComProbe')
$locked = $false
$processes = @()
try {
    $locked = $mutex.WaitOne(0)
    if (-not $locked) { throw 'Another application COM probe is running.' }
    foreach ($architecture in @('x86', 'x64')) {
        & (Join-Path $PSScriptRoot "obj\AppHostClient-$architecture.exe") --expect-unregistered
        if ($LASTEXITCODE -ne 0) { throw "$architecture test CLSID is active." }
    }
    New-Item -ItemType Directory -Path $settings | Out-Null
    $server = Start-Probe $app ('--omnirig-pid-probe "{0}" "{1}"' -f $settings, $library)
    $processes += $server
    if ((Read-Line $server) -ne 'READY isolated application COM host') { throw 'Unexpected host readiness.' }
    $seen = @()
    $clients = @()
    foreach ($architecture in @('x86', 'x64')) {
        $clientPath = Join-Path $PSScriptRoot "obj\GeneratedAppHostClient-$architecture.exe"
        $client = Start-Probe $clientPath '--pid-probe'
        $processes += $client
        $clients += $client
        $ready = Read-Line $client
        if ($ready -ne "READY pid $($client.Id) $architecture") { throw "Unexpected client response: $ready" }
        $actualPath = $client.MainModule.FileName
        if (-not [string]::Equals($actualPath, $clientPath, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Unexpected process executable: $actualPath"
        }
        $observations = @(Read-Observations $server)
        if ($seen.Count -eq 0) {
            $outside = @($observations | Where-Object { $_.Operation -eq 'OutsideRpc' })
            if ($outside.Count -ne 1 -or $outside[0].Status -eq 0) {
                throw 'Expected an explicit RPC error outside an incoming server call.'
            }
            Write-Host "OUTSIDE_RPC status=$($outside[0].Status) pid=$($outside[0].Pid)"
        }
        $newSessions = @($observations | Where-Object { $_.Session -and $_.Session -notin $seen } |
            Select-Object -ExpandProperty Session -Unique)
        if ($newSessions.Count -ne 2) { throw "Expected two new sessions for $architecture; got $($newSessions.Count)." }
        foreach ($session in $newSessions) {
            foreach ($operation in @('CreateInstance', 'Rig1', 'FreqA.get', 'FreqA.put', 'Advise')) {
                $matching = @($observations | Where-Object { $_.Session -eq $session -and $_.Operation -eq $operation })
                $expectedCount = if ($operation -in @('Rig1', 'FreqA.get', 'FreqA.put')) { 2 } else { 1 }
                if ($matching.Count -ne $expectedCount) { throw "Expected $expectedCount $operation calls for session $session." }
                if ($expectedCount -eq 2 -and @($matching | Where-Object {
                    $_.InterfaceUuid -eq '00020400-0000-0000-c000-000000000046'
                }).Count -ne 1) { throw "Expected one IDispatch call for $operation in session $session." }
                foreach ($entry in $matching) {
                    Write-Host ("CLIENT expectedPid={0} arch={1} exe={2} started={3:O} session={4} operation={5} rpcStatus={6} observedPid={7} locality={8} protocol={9} opnum={10} iid={11}" -f
                        $client.Id, $architecture, $actualPath, $client.StartTime.ToUniversalTime(), $session, $operation,
                        $entry.Status, $entry.Pid, $entry.Locality, $entry.ProtocolSequence, $entry.OpNum, $entry.InterfaceUuid)
                    if ($operation -ne 'CreateInstance' -and
                        ($entry.Status -ne 0 -or $entry.Locality -ne 1 -or $entry.Pid -ne $client.Id)) {
                        throw "RPC caller identity unavailable or incorrect for $architecture $operation."
                    }
                }
            }
        }
        $identity = @($observations | Where-Object {
            $_.Session -eq $newSessions[0] -and $_.Operation -eq 'FreqA.get'
        })[0]
        $identifiedProcess = [System.Diagnostics.Process]::GetProcessById([int]$identity.Pid)
        try {
            $identifiedPath = $identifiedProcess.MainModule.FileName
            if (-not [string]::Equals($identifiedPath, $actualPath, [StringComparison]::OrdinalIgnoreCase) -or
                $identifiedProcess.StartTime.ToUniversalTime() -ne $client.StartTime.ToUniversalTime()) {
                throw "Observed PID $($identity.Pid) resolved to an unexpected process identity."
            }
            Write-Host ("RESOLVED pid={0} name={1} exe={2} started={3:O}" -f
                $identifiedProcess.Id, $identifiedProcess.ProcessName, $identifiedPath,
                $identifiedProcess.StartTime.ToUniversalTime())
        } finally { $identifiedProcess.Dispose() }
        $seen += $newSessions
    }
    foreach ($client in $clients) {
        $client.StandardInput.WriteLine('STOP')
        if ((Read-Line $client) -ne 'PASS pid client' -or -not $client.WaitForExit(60000) -or $client.ExitCode -ne 0) {
            throw "PID $($client.Id) failed."
        }
    }
    $server.StandardInput.WriteLine('STOP')
    if (-not $server.WaitForExit(60000) -or $server.ExitCode -ne 0) {
        throw "PID probe host failed: $($server.StandardError.ReadToEnd())"
    }
    Write-Host 'PID probe completed with two simultaneous processes and two parent objects per process; no physical radio was connected.'
}
finally {
    foreach ($process in $processes) {
        if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
        $process.Dispose()
    }
    if (Test-Path -LiteralPath $settings) { Remove-Item -LiteralPath $settings -Force }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
