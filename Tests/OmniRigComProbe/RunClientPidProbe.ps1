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
function Read-Clients($server) {
    $server.StandardInput.WriteLine('PIDCLIENTS')
    $line = Read-Line $server
    if (-not $line.StartsWith('PIDCLIENTS ')) { throw "Unexpected server response: $line" }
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
                    if ($operation -ne 'CreateInstance' -and
                        ($null -eq $entry.Identity -or $entry.Identity.ProcessId -ne $client.Id -or
                         -not [string]::Equals($entry.Identity.ExecutablePath, $actualPath, [StringComparison]::OrdinalIgnoreCase) -or
                         ([datetimeoffset]$entry.Identity.CreationTimeUtc).UtcDateTime -ne $client.StartTime.ToUniversalTime())) {
                        throw "Cached process identity unavailable or incorrect for $architecture $operation`: $($entry.Identity | ConvertTo-Json -Compress); expected $($client.StartTime.ToUniversalTime().ToString('O')) $actualPath."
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
        $groups = @(Read-Clients $server)
        $group = @($groups | Where-Object { $_.Identity.ProcessId -eq $client.Id })
        if ($group.Count -ne 1 -or @($group[0].Sessions).Count -ne 2 -or
            -not $group[0].Rig1 -or $group[0].Rig2 -or
            @($group[0].Sessions | Where-Object { $_ -notin $newSessions }).Count -ne 0) {
            throw "Incorrect process grouping for $architecture."
        }
        Write-Host "GROUP pid=$($client.Id) sessions=$(@($group[0].Sessions).Count) rig1=$($group[0].Rig1) rig2=$($group[0].Rig2)"
        $seen += $newSessions
    }
    $clients[0].StandardInput.WriteLine('SHARE')
    $shared = Read-Line $clients[0]
    if (-not $shared.StartsWith('SHARE ')) { throw "Unexpected marshal response: $shared" }
    $clients[1].StandardInput.WriteLine('USE ' + $shared.Substring(6))
    if ((Read-Line $clients[1]) -ne 'PASS shared parent 0') { throw 'The second client could not use the shared parent.' }
    $groups = @(Read-Clients $server)
    $first = @($groups | Where-Object { $_.Identity.ProcessId -eq $clients[0].Id })
    $second = @($groups | Where-Object { $_.Identity.ProcessId -eq $clients[1].Id })
    if ($first.Count -ne 1 -or $second.Count -ne 1 -or
        @($first[0].Sessions | Where-Object { $_ -in $second[0].Sessions }).Count -ne 1) {
        throw 'Shared COM parent was not associated with both calling processes.'
    }
    Write-Host 'PASS shared parent grouped by calling process'
    $clients[1].StandardInput.WriteLine('STOP')
    if ((Read-Line $clients[1]) -ne 'PASS pid client' -or
        -not $clients[1].WaitForExit(60000) -or $clients[1].ExitCode -ne 0) {
        throw "PID $($clients[1].Id) failed."
    }
    $server.StandardInput.WriteLine('PIDARM')
    if ((Read-Line $server) -ne 'PIDARM OK') { throw 'Could not arm caller-exit probe.' }
    $clients[0].StandardInput.WriteLine('BLOCKREAD')
    $server.StandardInput.WriteLine('PIDWAIT')
    if ((Read-Line $server) -ne 'PIDWAIT OK') { throw 'The client call did not reach the server.' }
    Stop-Process -Id $clients[0].Id -Force
    if (-not $clients[0].WaitForExit(30000)) { throw 'The blocked test client did not exit.' }
    $server.StandardInput.WriteLine('PIDCONTINUE')
    if ((Read-Line $server) -ne 'PIDCONTINUE OK') { throw 'Could not continue caller-exit probe.' }
    $exitObservations = @()
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $exitObservations = @(Read-Observations $server)
        if (@($exitObservations | Where-Object { $_.Operation -eq 'AfterClientExit' }).Count -eq 1) { break }
        Start-Sleep -Milliseconds 100
    }
    foreach ($name in @('BeforeClientExit', 'AfterClientExit')) {
        $entry = @($exitObservations | Where-Object { $_.Operation -eq $name })
        if ($entry.Count -ne 1) { throw "Missing $name RPC observation." }
        if ($entry[0].Status -ne 0 -or $entry[0].Pid -ne $clients[0].Id -or $entry[0].Locality -ne 1) {
            throw "Unexpected RPC attributes for $name."
        }
        Write-Host ("CALLER_EXIT operation={0} rpcStatus={1} callStatus={2} observedPid={3}" -f
            $name, $entry[0].Status, $entry[0].CallStatus, $entry[0].Pid)
    }
    $cleared = $false
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        if (@(Read-Clients $server).Count -eq 0) { $cleared = $true; break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $cleared) { throw 'Exited client processes remained in the tracker.' }
    Write-Host 'PASS exited client groups removed'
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
    if (Test-Path -LiteralPath $settings) { Remove-Item -LiteralPath $settings -Recurse -Force }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
