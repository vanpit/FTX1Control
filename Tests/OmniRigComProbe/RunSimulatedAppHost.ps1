param([switch] $VerifyClientRundown, [switch] $VerifyHostShutdown, [switch] $VerifyArbitration, [switch] $VerifyReceiverProfiles,
    [switch] $VerifyConnectionPath, [switch] $VerifyEventDispatch, [switch] $VerifyPtt,
    [switch] $VerifyClientPtt,
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$branch = & git -C $root branch --show-current
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) { throw 'Active branch unavailable.' }
$branchDirectory = if ($branch -eq 'main') { '' } else { ($branch -replace '/', '-') + '\' }
$directory = Join-Path $root "bin\$branchDirectory$Configuration"
$app = Join-Path $directory 'FTX1Control.exe'
$library = Join-Path $directory 'OmniRig-independent.tlb'
$marker = Join-Path $directory '.ftx1-branch'
if (-not (Test-Path -LiteralPath $app -PathType Leaf) -or
    -not (Test-Path -LiteralPath $library -PathType Leaf) -or
    -not (Test-Path -LiteralPath $marker -PathType Leaf) -or
    (Get-Content -LiteralPath $marker -Raw).Trim() -ne $branch) {
    throw 'The application, independent type library, or branch marker is unavailable.'
}
$clsid = '{F1DAAF13-692C-4D09-A1BD-89B31C24C4E1}'
foreach ($hive in @([Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryHive]::LocalMachine)) {
    foreach ($view in @([Microsoft.Win32.RegistryView]::Registry32, [Microsoft.Win32.RegistryView]::Registry64)) {
        $registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view)
        try {
            $key = $registry.OpenSubKey("Software\Classes\CLSID\$clsid")
            if ($null -ne $key) { $key.Dispose(); throw 'The test CLSID is registered; refusing to run.' }
        } finally { $registry.Dispose() }
    }
}
$mutex = New-Object System.Threading.Mutex($false, 'Local\FTX1Control-AppHostComProbe')
$locked = $false
$processes = @()
$work = Join-Path $PSScriptRoot ('obj\Simulated-' + [Guid]::NewGuid().ToString('N'))
$settings = Join-Path $work 'settings'
try {
    $locked = $mutex.WaitOne(0)
    if (-not $locked) { throw 'Another application COM probe is running.' }
    New-Item -ItemType Directory -Path $settings -Force | Out-Null
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
    $generator = Join-Path $work 'GenerateInterop.exe'
    $interop = Join-Path $work 'OmniRigGenerated.dll'
    Copy-Item -LiteralPath $library -Destination (Join-Path $work 'OmniRig-independent.tlb')
    $currentBranch = & git -C $root branch --show-current
    if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) { throw 'Active branch changed before client compilation.' }
    & $compiler /nologo /target:exe "/out:$generator" (Join-Path $PSScriptRoot 'GenerateInterop.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Type-library importer compilation failed.' }
    Push-Location $work
    try {
        & $generator $library $interop
        if ($LASTEXITCODE -ne 0) { throw 'Type-library import failed.' }
    } finally { Pop-Location }
    $manifest = Join-Path $PSScriptRoot 'GeneratedClient.manifest'
    foreach ($architecture in @('x86', 'x64')) {
        $currentBranch = & git -C $root branch --show-current
        if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) { throw 'Active branch changed before client compilation.' }
        $client = Join-Path $work "SimulatedClient-$architecture.exe"
        & $compiler /nologo /target:exe "/platform:$architecture" "/win32manifest:$manifest" "/reference:$interop" "/out:$client" (Join-Path $PSScriptRoot 'SimulatedAppClient.cs')
        if ($LASTEXITCODE -ne 0) { throw "$architecture client compilation failed." }
        $check = Join-Path $work "Check-$architecture.exe"
        & $compiler /nologo /target:exe "/platform:$architecture" /reference:Microsoft.CSharp.dll "/out:$check" (Join-Path $PSScriptRoot 'AppHostClient.cs')
        if ($LASTEXITCODE -ne 0) { throw "$architecture isolation-check compilation failed." }
        & $check --expect-unregistered
        if ($LASTEXITCODE -ne 0) { throw "$architecture test CLSID is active." }
        if ($VerifyReceiverProfiles) {
            $currentBranch = & git -C $root branch --show-current
            if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) { throw 'Active branch changed before client compilation.' }
            $profile = Join-Path $work "ProfilesClient-$architecture.exe"
            & $compiler /nologo /target:exe "/platform:$architecture" "/win32manifest:$manifest" "/reference:$interop" "/out:$profile" (Join-Path $PSScriptRoot 'ReceiverProfilesClient.cs')
            if ($LASTEXITCODE -ne 0) { throw "$architecture receiver-profile client compilation failed." }
        }
    }
    function Test-HostShutdown {
        Send-Line $clients[0] 'SECONDROOT' 'PASS second parent'
        Send-Line $server 'BLOCKING' 'BLOCKING 3'
        if ($VerifyArbitration) {
            Send-Line $clients[0] 'ARB 1 14160000 accept' 'PASS arbitration accepted'
            $server.StandardInput.WriteLine('RESERVATIONS')
            $reservationLine = $server.StandardOutput.ReadLineAsync()
            if (-not $reservationLine.Wait(30000) -or $reservationLine.Result -notmatch '^RESERVATIONS [1-9][0-9]*$') {
                throw "The first client did not acquire a reservation: $($reservationLine.Result)."
            }
        }
        Send-Line $server 'STOPHOST' 'STOPHOST BLOCKED'
        Send-Line $clients[0] 'STOP' 'PASS simulated client'
        if (-not $clients[0].WaitForExit(30000) -or $clients[0].ExitCode -ne 0) {
            throw 'The first COM client did not exit normally.'
        }
        $onlyOne = $false
        for ($attempt = 0; $attempt -lt 100; $attempt++) {
            $server.StandardInput.WriteLine('BLOCKING')
            $line = $server.StandardOutput.ReadLineAsync()
            if (-not $line.Wait(30000)) { throw 'Timed out reading shutdown blockers.' }
            if ($line.Result -eq 'BLOCKING 1') { $onlyOne = $true; break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $onlyOne) { throw "Exited client's two sessions still block shutdown: $($line.Result)." }
        if ($VerifyArbitration) { Send-Line $server 'RESERVATIONS' 'RESERVATIONS 0' }
        Send-Line $server 'STOPHOST' 'STOPHOST BLOCKED'
        Stop-Process -Id $clients[1].Id -Force
        if (-not $clients[1].WaitForExit(30000)) { throw 'The second COM client did not exit.' }
        $stopped = $false
        for ($attempt = 0; $attempt -lt 100; $attempt++) {
            $server.StandardInput.WriteLine('STOPHOST')
            $line = $server.StandardOutput.ReadLineAsync()
            if (-not $line.Wait(30000)) { throw 'Timed out stopping the COM host.' }
            if ($line.Result -eq 'STOPHOST OK') { $stopped = $true; break }
            if ($line.Result -ne 'STOPHOST BLOCKED') { throw "Unexpected host result: $($line.Result)." }
            Start-Sleep -Milliseconds 100
        }
        if (-not $stopped) { throw 'The host remained blocked after both clients exited.' }
        Send-Line $server 'STARTHOST' 'STARTHOST OK'
        $replacement = Start-Probe (Join-Path $work 'SimulatedClient-x64.exe') ''
        $processes += $replacement
        Expect-Line $replacement 'READY simulated client x64'
        Send-Line $server 'STOPHOST' 'STOPHOST BLOCKED'
        Send-Line $replacement 'STOP' 'PASS simulated client'
        if (-not $replacement.WaitForExit(30000) -or $replacement.ExitCode -ne 0) {
            throw 'The replacement client did not exit normally.'
        }
        $server.StandardInput.WriteLine('STOP')
        if (-not $server.WaitForExit(30000) -or $server.ExitCode -ne 0) { throw 'The host did not exit cleanly.' }
        Write-Host 'PASS COM host shutdown and restart without forced garbage collection'
        return
    }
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
    function Expect-Line($process, [string] $expected) {
        $line = $process.StandardOutput.ReadLineAsync()
        if (-not $line.Wait(30000)) { throw "Timed out waiting for PID $($process.Id): $expected." }
        if ($line.Result -ne $expected) {
            if ($process.HasExited) { throw "Unexpected output '$($line.Result)': $($process.StandardError.ReadToEnd())" }
            throw "Unexpected output '$($line.Result)' from PID $($process.Id); expected '$expected'."
        }
        Write-Host $line.Result
    }
    function Send-Line($process, [string] $command, [string] $expected) {
        $process.StandardInput.WriteLine($command)
        Expect-Line $process $expected
    }
    function Read-Writes($process) {
        $process.StandardInput.WriteLine('WRITES')
        $line = $process.StandardOutput.ReadLineAsync()
        if (-not $line.Wait(30000)) { throw 'Timed out reading simulated CAT writes.' }
        if ($line.Result -notlike 'WRITES *') {
            throw "Cannot read simulated CAT writes: $($line.Result)."
        }
        return $line.Result
    }
    function Set-ClientProfiles($server, [int] $x86Priority, [int] $x64Priority, [bool] $x64CanTune) {
        $deny = @{ DisplayName = 'Unknown client'; Priority = 30; CanTuneFrequency = $false
            CanChangeMode = $false; CanChangeRouting = $false; CanControlPtt = $false }
        $x86 = @{ DisplayName = 'x86'; Priority = $x86Priority; CanTuneFrequency = $true
            CanChangeMode = $true; CanChangeRouting = $true; CanControlPtt = $true }
        $x64 = @{ DisplayName = 'x64'; Priority = $x64Priority; CanTuneFrequency = $x64CanTune
            CanChangeMode = $true; CanChangeRouting = $true; CanControlPtt = $true }
        $profiles = @{ Fallback = $deny; Applications = @(
            @{ ExecutablePath = (Join-Path $work 'SimulatedClient-x86.exe'); Profile = $x86 },
            @{ ExecutablePath = (Join-Path $work 'SimulatedClient-x64.exe'); Profile = $x64 }
        ) }
        $json = ConvertTo-Json -InputObject $profiles -Depth 6 -Compress
        $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
        Send-Line $server ("CLIENTPROFILES " + $encoded) 'CLIENTPROFILES OK'
    }
    function Set-ClientTunePermission($server, [int] $processId, [bool] $canTune) {
        $server.StandardInput.WriteLine("SAVECLIENTTUNE $processId $($canTune.ToString().ToLowerInvariant())")
        $line = $server.StandardOutput.ReadLineAsync()
        if (-not $line.Wait(30000) -or $line.Result -notlike 'CLIENTPERMISSIONS *') {
            throw "Could not read refreshed client permissions: $($line.Result)."
        }
        $hasFrequency = $line.Result -match '(^|[ ,])FREQ([ ,]|$)'
        if ($hasFrequency -ne $canTune) {
            throw "The active client's displayed FREQ permission was not refreshed: $($line.Result)."
        }
    }
    $hasExclusiveProbe = $VerifyReceiverProfiles -or $VerifyConnectionPath -or $VerifyEventDispatch
    $hasConflictingProbe = $VerifyArbitration -or $VerifyClientRundown `
        -or ($VerifyReceiverProfiles -and ($VerifyConnectionPath -or $VerifyEventDispatch)) `
        -or ($VerifyConnectionPath -and $VerifyEventDispatch)
    if (($VerifyPtt -or $VerifyClientPtt) -and ($hasExclusiveProbe -or $VerifyArbitration -or $VerifyClientRundown)) {
        throw 'PTT verification must run separately from other probe modes.'
    }
    if ($hasExclusiveProbe -and $hasConflictingProbe) {
        throw 'Receiver-profile, application-connection, and event-dispatch verification must run separately.'
    }
    $probe = if ($VerifyConnectionPath -or $VerifyEventDispatch) { '--omnirig-connection-probe' }
        elseif ($VerifyReceiverProfiles) { '--omnirig-profiles-probe' }
        elseif ($VerifyArbitration -or $VerifyClientPtt) { '--omnirig-arbitration-probe' } else { '--omnirig-cat-probe' }
    $server = Start-Probe $app ('{0} "{1}" "{2}"' -f $probe, $settings, $library)
    $processes += $server
    Expect-Line $server 'READY isolated application COM host'
    if ($VerifyArbitration -or $VerifyClientPtt) { Set-ClientProfiles $server 30 20 $true }
    if ($VerifyConnectionPath -or $VerifyEventDispatch) {
        Send-Line $server 'CONNECTNORMAL' 'OK CONNECTNORMAL'
        $startupWrites = (Read-Writes $server).Substring(7) -split '\|'
        $previous = -1
        foreach ($command in @('ID;', 'MS;', 'RI0;', 'FA;', 'FB;', 'FT;', 'MD0;', 'MD1;',
                'VM0;', 'VM1;', 'AG0;', 'AG1;', 'AI1;', 'ST;')) {
            $index = [Array]::IndexOf($startupWrites, $command, $previous + 1)
            if ($index -le $previous) { throw "The normal CAT startup sequence missed or reordered $command." }
            $previous = $index
        }
        $connectionClients = @()
        foreach ($architecture in @('x86', 'x64')) {
            $client = Start-Probe (Join-Path $work "SimulatedClient-$architecture.exe") ''
            $processes += $client
            $connectionClients += $client
            Expect-Line $client "READY simulated client $architecture"
        }
        Send-Line $server 'FRAME FA014100000;' 'OK FRAME'
        Send-Line $server 'GUIFREQUENCY' 'GUIFREQUENCY 14100000'
        foreach ($client in $connectionClients) { Send-Line $client 'CHECK' 'PASS AI and reads' }
        foreach ($client in $connectionClients) { Send-Line $client 'RESETMASK' 'PASS reset masks' }
        $beforeWrite = @((Read-Writes $server).Substring(7) -split '\|')
        Send-Line $connectionClients[0] 'WRITE' 'PASS write pending'
        Send-Line $server 'GUIFREQUENCY' 'GUIFREQUENCY 14100000'
        foreach ($client in $connectionClients) { Send-Line $client 'MASK 0' 'PASS masks' }
        $afterWrite = @((Read-Writes $server).Substring(7) -split '\|')
        if (@($afterWrite | Where-Object { $_ -eq 'FA014150000;' }).Count -ne 1) {
            throw 'The COM write did not produce exactly one expected CAT frequency command.'
        }
        if (@($afterWrite | Where-Object { $_ -eq 'FA;' }).Count -ne @($beforeWrite | Where-Object { $_ -eq 'FA;' }).Count) {
            throw 'COM reads or writes triggered an additional frequency poll.'
        }
        Send-Line $server 'FRAME FA014150000;' 'OK FRAME'
        Send-Line $server 'GUIFREQUENCY' 'GUIFREQUENCY 14150000'
        foreach ($client in $connectionClients) {
            Send-Line $client 'CONFIRMED' 'PASS write confirmed'
            Send-Line $client 'MASK 6' 'PASS masks'
        }
        Send-Line $server 'DISCONNECTNORMAL' 'OK DISCONNECTNORMAL'
        foreach ($client in $connectionClients) { Send-Line $client 'OFFLINE' 'PASS disconnect' }
        Send-Line $server 'CONNECTNORMAL' 'OK CONNECTNORMAL'
        foreach ($client in $connectionClients) { Send-Line $client 'NORMALONLINE' 'PASS normal reconnect' }
        Start-Sleep -Milliseconds 500
        foreach ($client in $connectionClients) { Send-Line $client 'RESETMASK' 'PASS reset masks' }
        Send-Line $server 'FRAME FA014250000;' 'OK FRAME'
        Send-Line $server 'GUIFREQUENCY' 'GUIFREQUENCY 14250000'
        foreach ($client in $connectionClients) {
            Send-Line $client 'FREQUENCY 14250000' 'PASS frequency'
            Send-Line $client 'MASK 6' 'PASS masks'
            Send-Line $client 'STOP' 'PASS simulated client'
            if (-not $client.WaitForExit(30000) -or $client.ExitCode -ne 0) { throw 'A connection client failed.' }
        }
        Send-Line $server 'DISCONNECTNORMAL' 'OK DISCONNECTNORMAL'
        $server.StandardInput.WriteLine('STOP')
        if (-not $server.WaitForExit(30000) -or $server.ExitCode -ne 0) { throw 'The connection host failed.' }
        foreach ($architecture in @('x86', 'x64')) {
            & (Join-Path $work "Check-$architecture.exe") --expect-unregistered
            if ($LASTEXITCODE -ne 0) { throw "$architecture test CLSID remained active." }
        }
        if ($VerifyEventDispatch) {
            Write-Host 'COM dispatch event regression passed for x86/x64 clients with simulated CAT; no physical radio was used.'
        } else {
            Write-Host 'Application connection and reconnect passed with simulated CAT; no physical radio was used.'
        }
        return
    }
    Send-Line $server 'FRAME RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;' 'OK FRAME'
    if ($VerifyReceiverProfiles) {
        $profileClients = @()
        foreach ($architecture in @('x86', 'x64')) {
            $client = Start-Probe (Join-Path $work "ProfilesClient-$architecture.exe") ''
            $processes += $client
            $profileClients += $client
            Expect-Line $client "READY profiles $architecture"
            Send-Line $client 'INITIAL' 'PASS profiles initial'
            Send-Line $client 'RESET' 'PASS profiles reset'
        }
        Send-Line $server 'FRAME ST1;' 'OK FRAME'
        foreach ($client in $profileClients) {
            Send-Line $client 'INITIAL' 'PASS profiles initial'
            Send-Line $client 'MASK 0 0' 'PASS profiles masks'
            Send-Line $client 'INVALID' 'PASS profiles constrained'
        }
        Send-Line $server 'WRITES' 'WRITES '
        Send-Line $profileClients[0] 'WRITE' 'PASS profiles pending'
        Send-Line $server 'WRITES' 'WRITES FA014200000;|FB007200000;'
        foreach ($client in $profileClients) { Send-Line $client 'MASK 0 0' 'PASS profiles masks' }
        Send-Line $server 'FRAME FA014200000;' 'OK FRAME'
        foreach ($client in $profileClients) { Send-Line $client 'MASK 6 0' 'PASS profiles masks' }
        foreach ($client in $profileClients) { Send-Line $client 'RESET' 'PASS profiles reset' }
        Send-Line $server 'FRAME FB007200000;' 'OK FRAME'
        foreach ($client in $profileClients) {
            Send-Line $client 'MASK 0 10' 'PASS profiles masks'
            Send-Line $client 'CONFIRMED' 'PASS profiles confirmed'
            Send-Line $client 'STOP' 'PASS profiles client'
            if (-not $client.WaitForExit(30000) -or $client.ExitCode -ne 0) { throw 'A profile client failed.' }
        }
        $server.StandardInput.WriteLine('STOP')
        if (-not $server.WaitForExit(30000) -or $server.ExitCode -ne 0) { throw 'The profile host failed.' }
        foreach ($architecture in @('x86', 'x64')) {
            & (Join-Path $work "Check-$architecture.exe") --expect-unregistered
            if ($LASTEXITCODE -ne 0) { throw "$architecture test CLSID remained active." }
        }
        Write-Host 'Receiver profiles passed in the application process with simulated CAT; no physical radio was used.'
        return
    }
    $clients = @()
    foreach ($architecture in @('x86', 'x64')) {
        $client = Start-Probe (Join-Path $work "SimulatedClient-$architecture.exe") ''
        $processes += $client
        $clients += $client
        Expect-Line $client "READY simulated client $architecture"
        if ($VerifyArbitration -and $architecture -eq 'x86') {
            $server.StandardInput.WriteLine('SESSIONIDS')
            $line = $server.StandardOutput.ReadLineAsync()
            if (-not $line.Wait(30000)) { throw 'Timed out reading COM session identifiers.' }
            if ($line.Result -notmatch '^SESSIONIDS ([0-9a-fA-F-]{36})$') {
                throw "Expected one COM session identifier: $($line.Result)."
            }
            $firstSession = $Matches[1]
        }
    }
    if ($VerifyHostShutdown) {
        Test-HostShutdown
        return
    }
    Send-Line $server 'SESSIONS' 'SESSIONS 2'
    if ($VerifyClientPtt) {
        Send-Line $server 'FRAME TX0;' 'OK FRAME'
        Send-Line $clients[0] 'PTTSTART' 'PASS PTT pending TX'
        Send-Line $server 'FRAME TX1;' 'OK FRAME'
        Stop-Process -Id $clients[0].Id -Force
        if (-not $clients[0].WaitForExit(30000)) { throw 'The PTT owner did not exit.' }
        $released = $false
        for ($attempt = 0; $attempt -lt 100; $attempt++) {
            if ((Read-Writes $server) -eq 'WRITES TX1;|TX0;') { $released = $true; break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $released) { throw 'Client process exit did not release CAT PTT.' }
        Send-Line $server 'FRAME TX0;' 'OK FRAME'
        Send-Line $clients[1] 'PTTSTART' 'PASS PTT pending TX'
        Send-Line $server 'FRAME TX1;' 'OK FRAME'
        Send-Line $clients[1] 'PTTSTOP' 'PASS PTT pending RX'
        Send-Line $server 'FRAME TX0;' 'OK FRAME'
        Send-Line $clients[1] 'STOP' 'PASS simulated client'
        if (-not $clients[1].WaitForExit(30000) -or $clients[1].ExitCode -ne 0) { throw 'The surviving client failed.' }
        $server.StandardInput.WriteLine('STOP')
        if (-not $server.WaitForExit(30000) -or $server.ExitCode -ne 0) { throw 'The client PTT host failed.' }
        Write-Host 'Client process PTT rundown passed using simulated CAT; no physical radio was used.'
        return
    }
    if ($VerifyPtt) {
        Send-Line $server 'FRAME TX0;' 'OK FRAME'
        foreach ($client in $clients) { Send-Line $client 'PTTMASK' 'PASS PTT masks' }
        Send-Line $clients[0] 'PTTSTART' 'PASS PTT pending TX'
        Send-Line $server 'WRITES' 'WRITES TX1;'
        Send-Line $clients[1] 'PTTCONFLICT' 'PASS PTT conflict'
        Send-Line $server 'FRAME TX1;' 'OK FRAME'
        foreach ($client in $clients) { Send-Line $client 'PTTCONFIRMED' 'PASS PTT confirmed TX' }
        Send-Line $clients[1] 'PTTSTOP' 'PASS PTT pending RX'
        Send-Line $server 'WRITES' 'WRITES TX1;|TX0;'
        Send-Line $server 'FRAME TX0;' 'OK FRAME'
        foreach ($client in $clients) {
            Send-Line $client 'PTTRECEIVED' 'PASS PTT confirmed RX'
            Send-Line $client 'STOP' 'PASS simulated client'
            if (-not $client.WaitForExit(30000) -or $client.ExitCode -ne 0) { throw 'A PTT client failed.' }
        }
        $server.StandardInput.WriteLine('STOP')
        if (-not $server.WaitForExit(30000) -or $server.ExitCode -ne 0) { throw 'The PTT host failed.' }
        Write-Host 'COM PTT checks passed using simulated CAT only; no physical radio was used.'
        return
    }
    Send-Line $server 'FRAME FA014100000;' 'OK FRAME'
    foreach ($client in $clients) { Send-Line $client 'CHECK' 'PASS AI and reads' }
    foreach ($client in $clients) { Send-Line $client 'RESETMASK' 'PASS reset masks' }
    Send-Line $server 'WRITES' 'WRITES '
    Send-Line $clients[0] 'WRITE' 'PASS write pending'
    Send-Line $server 'WRITES' 'WRITES FA014150000;'
    foreach ($client in $clients) { Send-Line $client 'MASK 0' 'PASS masks' }
    Send-Line $server 'FRAME FA014150000;' 'OK FRAME'
    foreach ($client in $clients) { Send-Line $client 'CONFIRMED' 'PASS write confirmed' }
    foreach ($client in $clients) { Send-Line $client 'MASK 6' 'PASS masks' }
    foreach ($client in $clients) { Send-Line $client 'RESETMASK' 'PASS reset masks' }
    Send-Line $server 'FRAME FA014150000;' 'OK FRAME'
    foreach ($client in $clients) { Send-Line $client 'MASK 0' 'PASS masks' }
    foreach ($client in $clients) { Send-Line $client 'PTTMASK' 'PASS PTT masks' }
    Send-Line $server 'WRITES' 'WRITES FA014150000;'
    $events = @(
        @{ Frame = 'FB007101000;'; Mask = 0x00000008; Route = '2048 65536 14150000 14150000' },
        @{ Frame = 'MD03;'; Mask = 0x00800000 },
        @{ Frame = 'FT1;'; Mask = 0x01001002; Route = '4096 65536 7101000 7101000' },
        @{ Frame = 'ST1;'; Mask = 0x00808802; Route = '2048 32768 14150000 7101000' },
        @{ Frame = 'FT0;'; Mask = 0x01001002; Route = '4096 32768 7101000 14150000' },
        @{ Frame = 'FT1;'; Mask = 0x00800802; Route = '2048 32768 14150000 7101000' },
        @{ Frame = 'TX1;'; Mask = 0x00400000 },
        @{ Frame = 'RX;'; Mask = 0x00200000 }
    )
    foreach ($event in $events) {
        foreach ($client in $clients) { Send-Line $client 'RESETMASK' 'PASS reset masks' }
        Send-Line $server ("FRAME " + $event.Frame) 'OK FRAME'
        foreach ($client in $clients) { Send-Line $client ("MASK " + $event.Mask) 'PASS masks' }
        if ($event.ContainsKey('Route')) {
            foreach ($client in $clients) { Send-Line $client ("ROUTE " + $event.Route) 'PASS routing' }
        }
        if ($event.Frame -eq 'TX1;') {
            Send-Line $clients[0] 'ARB 1 14160000 reject' 'PASS arbitration rejected'
            Send-Line $clients[1] 'ARB 2 14170000 reject' 'PASS arbitration rejected'
            Send-Line $server 'WRITES' 'WRITES FA014150000;'
        }
    }
    Send-Line $server 'WRITES' 'WRITES FA014150000;'
    if ($VerifyArbitration) {
        Send-Line $clients[0] 'ARB 1 14160000 accept' 'PASS arbitration accepted'
        Send-Line $clients[1] 'ARB 1 14170000 reject' 'PASS arbitration rejected'
        Set-ClientProfiles $server 60 20 $true
        Send-Line $clients[1] 'ARB 1 14170000 accept' 'PASS arbitration accepted'
        Send-Line $clients[0] 'ARB 2 14180000 accept' 'PASS arbitration accepted'
        Send-Line $server 'GUIREJECT 14190000' 'GUIREJECT OK'
        Send-Line $clients[1] 'ARB 1 14190000 reject' 'PASS arbitration rejected'
        Set-ClientTunePermission $server $clients[1].Id $false
        Set-ClientTunePermission $server $clients[1].Id $true
        Set-ClientTunePermission $server $clients[1].Id $false
        $writesBeforeDeny = Read-Writes $server
        Send-Line $clients[1] 'DENYFREQ' 'PASS denied client read, write, and capability mask'
        if ((Read-Writes $server) -ne $writesBeforeDeny) {
            throw 'A denied frequency command emitted CAT data through an alternate execution path.'
        }
        $clients[0].StandardInput.WriteLine('SHARE')
        $shared = $clients[0].StandardOutput.ReadLineAsync()
        if (-not $shared.Wait(30000) -or -not $shared.Result.StartsWith('SHARE ')) {
            throw 'The first client could not marshal its COM parent.'
        }
        $writesBeforeSharedDeny = Read-Writes $server
        Send-Line $clients[1] ('SHAREDDENY ' + $shared.Result.Substring(6)) 'PASS shared parent caller denied'
        if ((Read-Writes $server) -ne $writesBeforeSharedDeny) {
            throw 'A denied shared-parent command emitted CAT data through an alternate execution path.'
        }
        Set-ClientProfiles $server 60 20 $true
        Send-Line $clients[0] 'WRITEFREQS' 'PASS frequency writes'
        Send-Line $server 'WRITES' 'WRITES FA014150000;|FA014160000;|FA014170000;|FA014180000;|FA014300000;|FA014310000;|FB007120000;'
    }
    else {
        Send-Line $clients[0] 'ARB 1 14160000 accept' 'PASS arbitration accepted'
        Send-Line $clients[1] 'ARB 2 14170000 accept' 'PASS arbitration accepted'
        Send-Line $server 'WRITES' 'WRITES FA014150000;|FA014160000;|FA014170000;'
        Send-Line $clients[0] 'WRITEFREQS' 'PASS frequency writes'
        Send-Line $server 'WRITES' 'WRITES FA014150000;|FA014160000;|FA014170000;|FA014300000;|FA014310000;|FB007120000;'
    }
    Send-Line $server 'FRAME FA014300000;' 'OK FRAME'
    Send-Line $server 'FRAME FA014310000;' 'OK FRAME'
    Send-Line $server 'FRAME FB007120000;' 'OK FRAME'
    foreach ($client in $clients) { Send-Line $client 'RESETMASK' 'PASS reset masks' }
    Send-Line $server 'ATTACHGUI' 'OK ATTACHGUI'
    Send-Line $server 'FRAME FA014200000;' 'OK FRAME'
    Send-Line $server 'GUIFREQUENCY' 'GUIFREQUENCY 14200000'
    foreach ($client in $clients) { Send-Line $client 'FREQUENCY 14200000' 'PASS frequency' }
    foreach ($client in $clients) { Send-Line $client 'MASK 6' 'PASS masks' }
    Send-Line $server 'DISCONNECT' 'OK DISCONNECT'
    foreach ($client in $clients) { Send-Line $client 'OFFLINE' 'PASS disconnect' }
    Send-Line $server 'CONNECT' 'OK CONNECT'
    foreach ($client in $clients) { Send-Line $client 'ONLINE' 'PASS reconnect' }
    $writesAfterReconnect = Read-Writes $server
    Send-Line $clients[0] 'ARB 1 14250000 reject' 'PASS arbitration rejected'
    Send-Line $clients[1] 'ARB 2 14260000 reject' 'PASS arbitration rejected'
    if ((Read-Writes $server) -ne $writesAfterReconnect) {
        throw 'A rejected command wrote CAT data after reconnect.'
    }
    foreach ($client in $clients) {
        Send-Line $client 'STOP' 'PASS simulated client'
        if (-not $client.WaitForExit(30000) -or $client.ExitCode -ne 0) { throw 'A client did not exit cleanly.' }
    }
    $released = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        $server.StandardInput.WriteLine('SESSIONS')
        $line = $server.StandardOutput.ReadLineAsync()
        if (-not $line.Wait(30000)) { throw 'Timed out checking released COM sessions.' }
        if ($line.Result -eq 'SESSIONS 0') { $released = $true; break }
        if ($line.Result -notmatch '^SESSIONS [0-9]+$') { throw "Unexpected session count: $($line.Result)." }
        Start-Sleep -Seconds 1
    }
    if (-not $released) { throw "COM sessions remained alive after both clients exited: $($line.Result)." }
    Write-Host 'PASS released COM sessions'
    if ($VerifyArbitration) { Send-Line $server ("PRIORITY $firstSession 60") 'PRIORITY MISSING' }
    if ($VerifyClientRundown) {
        Send-Line $server 'FRAME RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;' 'OK FRAME'
        $clients = @()
        foreach ($architecture in @('x86', 'x64')) {
            $client = Start-Probe (Join-Path $work "SimulatedClient-$architecture.exe") ''
            $processes += $client
            $clients += $client
            Expect-Line $client "READY simulated client $architecture"
        }
        Send-Line $server 'SESSIONS' 'SESSIONS 2'
        $rundown = [System.Diagnostics.Stopwatch]::StartNew()
        Stop-Process -Id $clients[0].Id -Force
        if (-not $clients[0].WaitForExit(30000)) { throw 'The terminated client did not exit.' }
        Send-Line $server 'FRAME FA014100000;' 'OK FRAME'
        Send-Line $clients[1] 'CHECK' 'PASS AI and reads'
        $released = $false
        for ($attempt = 0; $attempt -lt 96; $attempt++) {
            $server.StandardInput.WriteLine('SESSIONS')
            $line = $server.StandardOutput.ReadLineAsync()
            if (-not $line.Wait(30000)) { throw 'Timed out checking the terminated COM client.' }
            if ($line.Result -eq 'SESSIONS 1') { $released = $true; break }
            if ($line.Result -notmatch '^SESSIONS [0-9]+$') { throw "Unexpected session count: $($line.Result)." }
            Start-Sleep -Seconds 5
        }
        if (-not $released) { throw "The terminated client's COM session remained alive: $($line.Result)." }
        $rundown.Stop()
        Send-Line $clients[1] 'STOP' 'PASS simulated client'
        if (-not $clients[1].WaitForExit(30000) -or $clients[1].ExitCode -ne 0) { throw 'The surviving client failed.' }
        Write-Host ("PASS terminated COM client; session collected after {0:F1} seconds" -f $rundown.Elapsed.TotalSeconds)
    }
    $server.StandardInput.WriteLine('STOP')
    if (-not $server.WaitForExit(30000) -or $server.ExitCode -ne 0) {
        throw "The application host did not exit cleanly: $($server.StandardError.ReadToEnd())"
    }
    foreach ($architecture in @('x86', 'x64')) {
        & (Join-Path $work "Check-$architecture.exe") --expect-unregistered
        if ($LASTEXITCODE -ne 0) { throw "$architecture test CLSID remained active." }
    }
    Write-Host 'Application process, simulated CAT, and x86/x64 COM clients passed. No physical radio was used.'
}
finally {
    foreach ($process in $processes) {
        if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
        $process.Dispose()
    }
    foreach ($name in @('omnirig.json', 'connection.json', 'omnirig-client-profiles.json')) {
        $testSettings = Join-Path $settings $name
        if (Test-Path -LiteralPath $testSettings) { Remove-Item -LiteralPath $testSettings -Force }
    }
    if (Test-Path -LiteralPath $settings) { Remove-Item -LiteralPath $settings -Recurse -Force }
    foreach ($name in @('GenerateInterop.exe', 'OmniRigGenerated.dll', 'OmniRig-independent.tlb',
            'SimulatedClient-x86.exe', 'SimulatedClient-x64.exe', 'Check-x86.exe', 'Check-x64.exe',
            'ProfilesClient-x86.exe', 'ProfilesClient-x64.exe')) {
        $path = Join-Path $work $name
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Force }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
