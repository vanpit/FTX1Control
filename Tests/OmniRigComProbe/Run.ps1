param([string] $IndependentTypeLibrary)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$branch = & git -C $root branch --show-current
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) {
    throw 'Unable to determine the active Git branch.'
}
Write-Host "Active branch: $branch"

$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw "C# compiler not found: $compiler"
}
$output = Join-Path $PSScriptRoot 'obj'
New-Item -ItemType Directory -Force -Path $output | Out-Null
$source = Join-Path $PSScriptRoot 'Program.cs'

$mutex = New-Object System.Threading.Mutex($false, 'Local\FTX1Control-OmniRigComProbe')
$locked = $false
$processes = @()
try {
    $locked = $mutex.WaitOne(0)
    if (-not $locked) { throw 'Another isolated COM probe is running.' }
    foreach ($architecture in @('x86', 'x64')) {
        $executable = Join-Path $output "OmniRigProbe-$architecture.exe"
        & $compiler /nologo /target:exe "/platform:$architecture" "/out:$executable" $source
        if ($LASTEXITCODE -ne 0) { throw "$architecture probe compilation failed." }
        & $executable --expect-unregistered
        if ($LASTEXITCODE -ne 0) { throw "$architecture COM activation probe failed." }

        $client = Join-Path $output "IsolatedClient-$architecture.exe"
        & $compiler /nologo /target:exe "/platform:$architecture" /reference:Microsoft.CSharp.dll "/out:$client" (Join-Path $PSScriptRoot 'IsolatedClient.cs')
        if ($LASTEXITCODE -ne 0) { throw "$architecture client compilation failed." }
    }
    $serverExecutable = Join-Path $output 'IsolatedServer-x64.exe'
    & $compiler /nologo /target:exe /platform:x64 /reference:Microsoft.CSharp.dll "/out:$serverExecutable" (Join-Path $PSScriptRoot 'IsolatedServer.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Isolated server compilation failed.' }

    function Start-ProbeProcess([string] $executable, [string] $arguments) {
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
        if (-not $process.Start()) { throw "Unable to start $executable" }
        return $process
    }
    function Read-ProbeLine($process) {
        $read = $process.StandardOutput.ReadLineAsync()
        if (-not $read.Wait(15000)) { throw "Timed out waiting for PID $($process.Id)." }
        if ($null -eq $read.Result) {
            throw "PID $($process.Id) ended: $($process.StandardError.ReadToEnd())"
        }
        return $read.Result
    }

    $currentBranch = & git -C $root branch --show-current
    if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) {
        throw 'The active branch changed before building the prototype host.'
    }
    $project = Join-Path $root 'Tests\OmniRigChecks\OmniRigChecks.csproj'
    & dotnet build $project -c Debug --no-restore -v minimal -p:Platform=AnyCPU
    if ($LASTEXITCODE -ne 0) { throw 'Prototype host compilation failed.' }
    $hostDll = Join-Path $root 'Tests\OmniRigChecks\bin\Debug\net10.0-windows\OmniRigChecks.dll'
    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
    $hostArguments = '"{0}" --isolated-com-host' -f $hostDll
    if ($IndependentTypeLibrary) {
        $library = (Resolve-Path -LiteralPath $IndependentTypeLibrary).Path
        $hostArguments += ' "{0}"' -f $library
    }
    $prototypeServer = Start-ProbeProcess $dotnet $hostArguments
    $processes += $prototypeServer
    if ((Read-ProbeLine $prototypeServer) -ne 'READY') { throw 'Prototype host failed to start.' }
    function Read-PrototypeReady($client, [string] $architecture) {
        $line = Read-ProbeLine $client
        Write-Host $line
        if ($line -notmatch "^READY prototype architecture=$architecture pid=(\d+) commandSecurity=([0-9A-F]{8}/[0-9A-F]{8}/\d+/\d+)$") {
            throw "$architecture prototype client did not report readiness."
        }
        $pidValue = $Matches[1]
        $parentResult = Read-ProbeLine $client
        Write-Host $parentResult
        if ($parentResult -notmatch '^PARENT dispatch=0x[0-9A-F]{8} interface=0x[0-9A-F]{8}$') {
            throw "$architecture prototype parent-interface probe failed."
        }
        $typeInfoResult = Read-ProbeLine $client
        Write-Host $typeInfoResult
        if ($typeInfoResult -notmatch '^TYPEINFO countHRESULT=0x[0-9A-F]{8} count=\d+ infoHRESULT=0x[0-9A-F]{8}$') {
            throw "$architecture prototype type-info probe failed."
        }
        if ($IndependentTypeLibrary -and $typeInfoResult -ne 'TYPEINFO countHRESULT=0x00000000 count=1 infoHRESULT=0x00000000') {
            throw "$architecture prototype did not expose the supplied type library."
        }
        $earlyBindingResult = Read-ProbeLine $client
        Write-Host $earlyBindingResult
        if ($earlyBindingResult -ne 'EARLY_BINDING QI=0x00000000 frequency=14250000 write=14270000' -and
            ($earlyBindingResult -notmatch '^EARLY_BINDING QI=0x[0-9A-F]{8}$' -or
                $earlyBindingResult -eq 'EARLY_BINDING QI=0x00000000')) {
            throw "$architecture prototype early-binding probe failed."
        }
        if ($IndependentTypeLibrary -and
            $earlyBindingResult -ne 'EARLY_BINDING QI=0x00000000 frequency=14250000 write=14270000') {
            throw "$architecture prototype early binding was unavailable with the supplied type library."
        }
        $typedBindingResult = Read-ProbeLine $client
        Write-Host $typedBindingResult
        if ($typedBindingResult -ne 'EARLY_BOUND_TYPED frequency=14250000 write=14280000' -and
            $typedBindingResult -notmatch '^EARLY_BOUND_TYPED unavailable QI=0x[0-9A-F]{8}$') {
            throw "$architecture typed early-binding probe failed."
        }
        if ($IndependentTypeLibrary -and
            $typedBindingResult -ne 'EARLY_BOUND_TYPED frequency=14250000 write=14280000') {
            throw "$architecture typed early binding was unavailable with the supplied type library."
        }
        $typedTypeInfoResult = Read-ProbeLine $client
        Write-Host $typedTypeInfoResult
        if ($typedTypeInfoResult -notmatch '^TYPED_TYPEINFO (countHRESULT=0x[0-9A-F]{8} count=\d+|unavailable QI=0x[0-9A-F]{8})$') {
            throw "$architecture typed type-info probe failed."
        }
        $dynamicResult = Read-ProbeLine $client
        Write-Host $dynamicResult
        if ($dynamicResult -notin @('DYNAMIC_OK', 'DYNAMIC_TYPEINFO_UNAVAILABLE HRESULT=0x80131165')) {
            throw "$architecture prototype client failed."
        }
        if ($IndependentTypeLibrary -and $dynamicResult -ne 'DYNAMIC_OK') {
            throw "$architecture prototype dynamic binding did not use the supplied type library."
        }
        $dynamicParentPort = Read-ProbeLine $client
        Write-Host $dynamicParentPort
        if ($dynamicParentPort -notin @('DYNAMIC_PARENT_PORT_OK', 'DYNAMIC_PARENT_PORT_UNAVAILABLE HRESULT=0x80131165')) {
            throw "$architecture parent/port dynamic probe failed."
        }
        if ($IndependentTypeLibrary -and $dynamicParentPort -ne 'DYNAMIC_PARENT_PORT_OK') {
            throw "$architecture parent/port did not expose the supplied type library."
        }
        return $pidValue
    }
    $prototypeFirst = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x86.exe') 'prototype-first'
    $processes += $prototypeFirst
    $prototypeFirstPid = Read-PrototypeReady $prototypeFirst 'x86'
    $prototypeSecond = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x64.exe') 'prototype-second'
    $processes += $prototypeSecond
    $prototypeSecondPid = Read-PrototypeReady $prototypeSecond 'x64'
    if ($prototypeFirstPid -eq $prototypeSecondPid -or
        (Read-ProbeLine $prototypeSecond) -ne 'PASS' -or
        -not $prototypeSecond.WaitForExit(15000) -or $prototypeSecond.ExitCode -ne 0) {
        throw 'Second prototype client failed.'
    }
    $prototypeFirst.StandardInput.WriteLine('continue')
    if ((Read-ProbeLine $prototypeFirst) -ne 'PASS' -or
        -not $prototypeFirst.WaitForExit(15000) -or $prototypeFirst.ExitCode -ne 0) {
        throw 'First prototype client failed.'
    }
    foreach ($architecture in @('x86', 'x64')) {
        $abandoned = Start-ProbeProcess (Join-Path $output "IsolatedClient-$architecture.exe") 'prototype-abandon'
        $processes += $abandoned
        $line = Read-ProbeLine $abandoned
        Write-Host $line
        if ($line -notmatch "^READY abandoned-event-client architecture=$architecture pid=\d+$") {
            throw "$architecture abandoned-event client did not report readiness."
        }
        $abandoned.StandardInput.WriteLine('exit')
        if (-not $abandoned.WaitForExit(15000) -or $abandoned.ExitCode -ne 0) {
            throw "$architecture abandoned-event client did not exit."
        }
        $recovery = Start-ProbeProcess (Join-Path $output "IsolatedClient-$architecture.exe") 'prototype-recover'
        $processes += $recovery
        if ((Read-ProbeLine $recovery) -ne 'PASS abandoned-event-recovery' -or
            -not $recovery.WaitForExit(15000) -or $recovery.ExitCode -ne 0) {
            throw "$architecture abandoned-event recovery failed."
        }
    }
    foreach ($architecture in @('x86', 'x64')) {
        $parentClient = Start-ProbeProcess (Join-Path $output "IsolatedClient-$architecture.exe") 'factory-parents'
        $processes += $parentClient
        $lockLine = Read-ProbeLine $parentClient
        Write-Host $lockLine
        if ($lockLine -notmatch '^Factory lock probe: results 0x[0-9A-F]{8}, 0x[0-9A-F]{8}; counts \d+, \d+, \d+, \d+, \d+\.$') {
            throw "$architecture factory lock probe did not report its observations."
        }
        $line = Read-ProbeLine $parentClient
        Write-Host $line
        if ($line -ne "PASS factory parents architecture=$architecture" -or
            -not $parentClient.WaitForExit(15000) -or $parentClient.ExitCode -ne 0) {
            throw "$architecture factory parent activation test failed."
        }
    }
    $prototypeServer.StandardInput.WriteLine('stop')
    if (-not $prototypeServer.WaitForExit(15000) -or $prototypeServer.ExitCode -ne 0) {
        throw 'Prototype host did not stop cleanly.'
    }
    foreach ($architecture in @('x86', 'x64')) {
        & (Join-Path $output "OmniRigProbe-$architecture.exe") --expect-unregistered
        if ($LASTEXITCODE -ne 0) { throw 'Prototype host class remained active after shutdown.' }
    }

    $currentBranch = & git -C $root branch --show-current
    if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) {
        throw 'The active branch changed before building the simulated CAT host.'
    }
    $catProject = Join-Path $root 'Tests\CatSerialConnectionChecks\CatSerialConnectionChecks.csproj'
    & dotnet build $catProject -c Debug --no-restore -v minimal -p:Platform=AnyCPU
    if ($LASTEXITCODE -ne 0) { throw 'Simulated CAT host compilation failed.' }
    $catHostDll = Join-Path $root 'Tests\CatSerialConnectionChecks\bin\Debug\net10.0\CatSerialConnectionChecks.dll'
    $catServer = Start-ProbeProcess $dotnet ('"{0}" --isolated-cat-com-host' -f $catHostDll)
    $processes += $catServer
    if ((Read-ProbeLine $catServer) -ne 'READY') { throw 'Simulated CAT host failed to start.' }
    foreach ($architecture in @('x86', 'x64')) {
        $catClient = Start-ProbeProcess (Join-Path $output "IsolatedClient-$architecture.exe") 'cat-bridge'
        $processes += $catClient
        $line = Read-ProbeLine $catClient
        Write-Host $line
        if ($line -ne "PASS CAT bridge architecture=$architecture" -or
            -not $catClient.WaitForExit(15000) -or $catClient.ExitCode -ne 0) {
            throw "$architecture COM-to-CAT bridge test failed."
        }
    }
    foreach ($architecture in @('x86', 'x64')) {
        $statusClient = Start-ProbeProcess (Join-Path $output "IsolatedClient-$architecture.exe") 'cat-status'
        $processes += $statusClient
        $line = Read-ProbeLine $statusClient
        Write-Host $line
        if ($line -ne "PASS CAT status architecture=$architecture" -or
            -not $statusClient.WaitForExit(15000) -or $statusClient.ExitCode -ne 0) {
            throw "$architecture COM status event test failed."
        }
    }
    foreach ($architecture in @('x86', 'x64')) {
        $staleClient = Start-ProbeProcess (Join-Path $output "IsolatedClient-$architecture.exe") 'cat-stale-routing'
        $processes += $staleClient
        $line = Read-ProbeLine $staleClient
        Write-Host $line
        if ($line -ne "PASS CAT stale routing architecture=$architecture" -or
            -not $staleClient.WaitForExit(15000) -or $staleClient.ExitCode -ne 0) {
            throw "$architecture COM stale-routing test failed."
        }
    }
    $statusFirst = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x86.exe') 'cat-status-first'
    $processes += $statusFirst
    if ((Read-ProbeLine $statusFirst) -ne 'READY CAT status observer') { throw 'Status observer did not start.' }
    $statusSecond = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x64.exe') 'cat-status-second'
    $processes += $statusSecond
    if ((Read-ProbeLine $statusSecond) -ne 'READY CAT status offline') { throw 'Status actor missed disconnect.' }
    $statusFirst.StandardInput.WriteLine('offline')
    if ((Read-ProbeLine $statusFirst) -ne 'PASS CAT status observer offline') { throw 'Status observer missed disconnect.' }
    $statusSecond.StandardInput.WriteLine('reconnect')
    if ((Read-ProbeLine $statusSecond) -ne 'PASS CAT status actor' -or
        -not $statusSecond.WaitForExit(15000) -or $statusSecond.ExitCode -ne 0) {
        throw 'Status actor missed reconnect.'
    }
    $statusFirst.StandardInput.WriteLine('online')
    if ((Read-ProbeLine $statusFirst) -ne 'PASS CAT status observer' -or
        -not $statusFirst.WaitForExit(15000) -or $statusFirst.ExitCode -ne 0) {
        throw 'Status observer missed reconnect.'
    }
    $catFirst = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x86.exe') 'cat-first'
    $processes += $catFirst
    if ((Read-ProbeLine $catFirst) -ne 'READY CAT client') { throw 'First CAT client did not start.' }
    $catSecond = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x64.exe') 'cat-second'
    $processes += $catSecond
    if ((Read-ProbeLine $catSecond) -ne 'PASS CAT concurrent client' -or
        -not $catSecond.WaitForExit(15000) -or $catSecond.ExitCode -ne 0) {
        throw 'Second concurrent CAT client failed.'
    }
    $catFirst.StandardInput.WriteLine('continue')
    if ((Read-ProbeLine $catFirst) -ne 'PASS CAT concurrent client' -or
        -not $catFirst.WaitForExit(15000) -or $catFirst.ExitCode -ne 0) {
        throw 'First concurrent CAT client failed.'
    }
    $catEventsFirst = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x86.exe') 'cat-events-first'
    $processes += $catEventsFirst
    if ((Read-ProbeLine $catEventsFirst) -ne 'READY CAT events') { throw 'First CAT event client did not start.' }
    $catEventsSecond = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x64.exe') 'cat-events-second'
    $processes += $catEventsSecond
    if ((Read-ProbeLine $catEventsSecond) -ne 'PASS CAT concurrent events' -or
        -not $catEventsSecond.WaitForExit(15000) -or $catEventsSecond.ExitCode -ne 0) {
        throw 'Second concurrent CAT event client failed.'
    }
    $catEventsFirst.StandardInput.WriteLine('continue')
    if ((Read-ProbeLine $catEventsFirst) -ne 'PASS CAT concurrent events' -or
        -not $catEventsFirst.WaitForExit(15000) -or $catEventsFirst.ExitCode -ne 0) {
        throw 'First concurrent CAT event client failed.'
    }
    $catServer.StandardInput.WriteLine('stop')
    if (-not $catServer.WaitForExit(15000) -or $catServer.ExitCode -ne 0) {
        throw 'Simulated CAT host did not stop cleanly.'
    }
    foreach ($architecture in @('x86', 'x64')) {
        & (Join-Path $output "OmniRigProbe-$architecture.exe") --expect-unregistered
        if ($LASTEXITCODE -ne 0) { throw 'Simulated CAT host class remained active after shutdown.' }
    }

    $server = Start-ProbeProcess $serverExecutable ''
    $processes += $server
    if ((Read-ProbeLine $server) -ne 'READY') { throw 'Isolated server failed to start.' }
    $first = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x86.exe') 'first'
    $processes += $first
    $firstLine = Read-ProbeLine $first
    Write-Host $firstLine
    $second = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x64.exe') 'second'
    $processes += $second
    $secondLine = Read-ProbeLine $second
    Write-Host $secondLine
    if ($firstLine -notmatch '^READY architecture=x86 pid=(\d+) rig=([^ ]+)') {
        throw 'First client did not report an x86 PID and rig identity.'
    }
    $firstPid = $Matches[1]
    $firstRig = $Matches[2]
    if ($secondLine -notmatch '^READY architecture=x64 pid=(\d+) rig=([^ ]+)') {
        throw 'Second client did not report an x64 PID and rig identity.'
    }
    if ($Matches[1] -eq $firstPid -or $Matches[2] -ne $firstRig) {
        throw 'Clients must be distinct processes using the same test rig.'
    }
    if ((Read-ProbeLine $second) -ne 'PASS') { throw 'Second client failed.' }
    $first.StandardInput.WriteLine('continue')
    if ((Read-ProbeLine $first) -ne 'PASS') { throw 'First client failed.' }
    foreach ($client in @($first, $second)) {
        if (-not $client.WaitForExit(15000) -or $client.ExitCode -ne 0) {
            throw "Client PID $($client.Id) failed."
        }
    }
    $eventsFirst = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x86.exe') 'events-first'
    $processes += $eventsFirst
    $eventsFirstLine = Read-ProbeLine $eventsFirst
    Write-Host $eventsFirstLine
    if ($eventsFirstLine -notmatch '^READY events architecture=x86 pid=\d+$') {
        throw 'First event client did not subscribe.'
    }
    $eventsSecond = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x64.exe') 'events-second'
    $processes += $eventsSecond
    $eventsSecondLine = Read-ProbeLine $eventsSecond
    Write-Host $eventsSecondLine
    if ($eventsSecondLine -notmatch '^READY events architecture=x64 pid=\d+$') {
        throw 'Second event client did not subscribe.'
    }
    if ((Read-ProbeLine $eventsSecond) -ne 'PASS' -or
        -not $eventsSecond.WaitForExit(15000) -or $eventsSecond.ExitCode -ne 0) {
        throw 'Second event client failed.'
    }
    $eventsFirst.StandardInput.WriteLine('continue')
    if ((Read-ProbeLine $eventsFirst) -ne 'PASS' -or
        -not $eventsFirst.WaitForExit(15000) -or $eventsFirst.ExitCode -ne 0) {
        throw 'First event client failed.'
    }
    $crashed = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x86.exe') 'crash'
    $processes += $crashed
    Write-Host (Read-ProbeLine $crashed)
    Stop-Process -Id $crashed.Id -Force
    if (-not $crashed.WaitForExit(15000)) { throw 'Client did not terminate.' }
    $verify = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x64.exe') 'verify'
    $processes += $verify
    Write-Host (Read-ProbeLine $verify)
    if ((Read-ProbeLine $verify) -ne 'PASS' -or
        -not $verify.WaitForExit(15000) -or $verify.ExitCode -ne 0) {
        throw 'Client could not use the test server after abnormal termination.'
    }
    $server.StandardInput.WriteLine('stop')
    if (-not $server.WaitForExit(15000) -or $server.ExitCode -ne 0) {
        throw 'Isolated server did not stop cleanly.'
    }
    foreach ($architecture in @('x86', 'x64')) {
        & (Join-Path $output "OmniRigProbe-$architecture.exe") --expect-unregistered
        if ($LASTEXITCODE -ne 0) { throw 'Test class remained active after server shutdown.' }
    }
    $restarted = Start-ProbeProcess $serverExecutable ''
    $processes += $restarted
    if ((Read-ProbeLine $restarted) -ne 'READY') { throw 'Isolated server failed to restart.' }
    $single = Start-ProbeProcess (Join-Path $output 'IsolatedClient-x86.exe') 'single'
    $processes += $single
    Write-Host (Read-ProbeLine $single)
    if ((Read-ProbeLine $single) -ne 'PASS' -or
        -not $single.WaitForExit(15000) -or $single.ExitCode -ne 0) {
        throw 'Client failed after server restart.'
    }
    $restarted.StandardInput.WriteLine('stop')
    if (-not $restarted.WaitForExit(15000) -or $restarted.ExitCode -ne 0) {
        throw 'Restarted server did not stop cleanly.'
    }
    Write-Host 'Simulated rig, connection points, client termination and server restart passed.'
}
finally {
    foreach ($process in $processes) {
        if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force; $process.WaitForExit() }
        $process.Dispose()
    }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
