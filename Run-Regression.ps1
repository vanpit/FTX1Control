param(
    [ValidateRange(1, 3600)][int] $TestTimeoutSeconds = 180,
    [ValidateRange(1, 3600)][int] $BuildTimeoutSeconds = 300,
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source
$results = New-Object 'System.Collections.Generic.List[object]'
$script:ssbSummary = $null
$script:ssbXfail = 0
$script:ssbXpass = 0

function Stop-OwnedProcessTree([int] $rootId, [datetime] $rootStartTime) {
    $snapshot = @(Get-CimInstance Win32_Process)
    $rootProcess = $snapshot | Where-Object { $_.ProcessId -eq $rootId } | Select-Object -First 1
    if ($null -eq $rootProcess -or
        [Math]::Abs(($rootStartTime - $rootProcess.CreationDate).TotalMilliseconds) -ge 1) {
        return
    }
    $descendants = New-Object 'System.Collections.Generic.List[object]'
    $pending = New-Object 'System.Collections.Generic.Queue[int]'
    $pending.Enqueue($rootId)
    while ($pending.Count -gt 0) {
        $parent = $pending.Dequeue()
        foreach ($child in @($snapshot | Where-Object { $_.ParentProcessId -eq $parent })) {
            $descendants.Add($child)
            $pending.Enqueue([int]$child.ProcessId)
        }
    }
    $owned = @($rootProcess) + $descendants.ToArray()
    for ($i = $owned.Count - 1; $i -ge 0; $i--) {
        $item = $owned[$i]
        $process = Get-Process -Id $item.ProcessId -ErrorAction SilentlyContinue
        if ($null -ne $process -and
            [Math]::Abs(($process.StartTime - $item.CreationDate).TotalMilliseconds) -lt 1) {
            Stop-Process -Id $item.ProcessId -Force -ErrorAction Stop
        }
    }
}

function Invoke-Bounded([string] $name, [string] $executable, [string] $arguments, [int] $timeout) {
    Write-Host "`n=== $name ==="
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $executable
    $info.Arguments = $arguments
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.CreateNoWindow = $true
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $info
    try {
        if (-not $process.Start()) { throw "Cannot start $executable." }
        $startTime = $process.StartTime
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $timedOut = -not $process.WaitForExit($timeout * 1000)
        if ($timedOut) {
            Stop-OwnedProcessTree $process.Id $startTime
            if (-not $process.WaitForExit(10000)) { throw "PID $($process.Id) did not terminate after timeout." }
        }
        $streamsClosed = $stdout.Wait(5000) -and $stderr.Wait(5000)
        $output = if ($stdout.IsCompleted) { $stdout.GetAwaiter().GetResult() } else { '' }
        $errors = if ($stderr.IsCompleted) { $stderr.GetAwaiter().GetResult() } else { '' }
        if (-not $streamsClosed) { $errors += "`nOutput streams did not close after process exit." }
        if ($output) { Write-Host $output.TrimEnd() }
        if ($errors) { Write-Host $errors.TrimEnd() }
        $watch.Stop()
        $status = if ($timedOut -or -not $streamsClosed -or $process.ExitCode -eq 124) { 'TIMEOUT' }
            elseif ($process.ExitCode -eq 0) { 'PASS' } else { 'FAIL' }
        Write-Host ("{0} {1} ({2:F1} s, exit {3})" -f $status, $name, $watch.Elapsed.TotalSeconds, $process.ExitCode)
        return [PSCustomObject]@{ Name = $name; Status = $status; Seconds = $watch.Elapsed.TotalSeconds
            ExitCode = $process.ExitCode; Output = $output + "`n" + $errors }
    } finally { $process.Dispose() }
}

if ($SelfTest) {
    $shell = (Get-Process -Id $PID).Path
    $probe = Start-Process -FilePath $shell -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 30' -PassThru
    try {
        $probeStart = $probe.StartTime
        Stop-OwnedProcessTree $probe.Id $probeStart.AddSeconds(-1)
        $probe.Refresh()
        if ($probe.HasExited) { throw 'The watchdog stopped a process with a mismatched start time.' }
    } finally {
        if (-not $probe.HasExited) {
            Stop-Process -Id $probe.Id -Force
            $probe.WaitForExit()
        }
        $probe.Dispose()
    }
    $childCommand = '-NoProfile -Command "$p=Start-Process -FilePath ''{0}'' -ArgumentList ''-NoProfile -Command Start-Sleep -Seconds 30'' -PassThru; Write-Output (''CHILD_PID='' + $p.Id); Start-Sleep -Seconds 30"' -f $shell
    $timeout = Invoke-Bounded 'watchdog self-test' $shell $childCommand 2
    $pass = Invoke-Bounded 'continuation self-test' $shell '-NoProfile -Command "exit 0"' 10
    $fail = Invoke-Bounded 'failure self-test' $shell '-NoProfile -Command "exit 1"' 10
    $hasChild = $timeout.Output -match 'CHILD_PID=(\d+)'
    $childAlive = $hasChild -and $null -ne (Get-Process -Id ([int]$Matches[1]) -ErrorAction SilentlyContinue)
    if ($timeout.Status -ne 'TIMEOUT' -or $timeout.Seconds -ge 8 -or $timeout.ExitCode -eq 0 -or
        -not $hasChild -or $childAlive -or $pass.Status -ne 'PASS' -or $fail.Status -ne 'FAIL') {
        throw 'Regression runner self-test failed.'
    }
    Write-Host 'PASS regression runner self-test'
    exit 0
}

$branch = & git -C $root branch --show-current
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) { throw 'Cannot determine the active branch.' }
Write-Host "Git branch: $branch"
$total = [Diagnostics.Stopwatch]::StartNew()
$projects = @(
    'CatSerialConnectionChecks', 'ConnectionTimeoutChecks', 'LocalApiChecks',
    'SsbSignalDetectorChecks', 'ComplexFftChecks', 'WindowsStartupChecks', 'UdpReceiverRetryChecks',
    'LocalApiViewModelChecks', 'Log4OmViewModelChecks', 'OmniRigChecks'
)
$built = @{}
foreach ($name in $projects) {
    $project = Join-Path $root "Tests\$name\$name.csproj"
    $currentBranch = & git -C $root branch --show-current
    if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) { throw 'The active branch changed before building.' }
    $build = Invoke-Bounded "build $name" $dotnet "build `"$project`" --no-restore -c Debug -v minimal" $BuildTimeoutSeconds
    if ($build.Status -eq 'FAIL' -and $build.Output -match 'NETSDK1004|NETSDK1064') {
        $restore = Invoke-Bounded "restore $name" $dotnet "restore `"$project`" -v minimal" $BuildTimeoutSeconds
        if ($restore.Status -eq 'PASS') {
            $currentBranch = & git -C $root branch --show-current
            if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) { throw 'The active branch changed before building.' }
            $build = Invoke-Bounded "build $name" $dotnet "build `"$project`" --no-restore -c Debug -v minimal" $BuildTimeoutSeconds
        } else { $build = $restore }
    }
    $built[$name] = $build.Status -eq 'PASS'
    if (-not $built[$name]) { $results.Add($build) }
}

function Run-Suite([string] $project, [string] $selector = '') {
    $name = if ($selector) { "$project $selector" } else { $project }
    if (-not $built[$project]) {
        Write-Host "SKIP $name (build failed)"
        $results.Add([PSCustomObject]@{ Name = $name; Status = 'SKIP'; Seconds = 0 })
        return
    }
    $framework = if ($project -eq 'OmniRigChecks') { 'net10.0-windows' } else { 'net10.0' }
    $dll = Join-Path $root "Tests\$project\bin\Debug\$framework\$project.dll"
    $result = Invoke-Bounded $name $dotnet "`"$dll`" $selector" $TestTimeoutSeconds
    $results.Add($result)
    if ($project -eq 'SsbSignalDetectorChecks' -and -not $selector -and
        $result.Output -match 'Summary:\s*PASS\s+(\d+),\s*FAIL\s+(\d+),\s*XFAIL\s+(\d+),\s*XPASS\s+(\d+)') {
        $script:ssbSummary = "PASS $($Matches[1]), FAIL $($Matches[2]), XFAIL $($Matches[3]), XPASS $($Matches[4])"
        $script:ssbXfail = [int]$Matches[3]
        $script:ssbXpass = [int]$Matches[4]
    }
}

foreach ($name in $projects) { Run-Suite $name }
Run-Suite 'ConnectionTimeoutChecks' '--radio-readiness-only'
$headless = @'
tray-power-off cat-display-lifecycle sdr-power-settings cat-port-loss power-off-ptt
panorama-ssb-markers sdr-vfo-sync-checks band-selection-mode osd-waterfall-speed osd-waterfall-settings
ham-panorama application-shutdown system-tray cat-ai-reconnect radio-silent-loss radio-reconnect
radio-connection-preferences cat-disconnect-ptt-failure omnirig-client-view omnirig-host-status
window-presentation pin-mode-arbitration-ui frequency-recovery-ui radio-tuning-state hdmi-tx-state
omnirig-bridge omnirig-settings radio-command-arbiter ssb-acquisition-lifecycle ssb-detections
pin-osd pin-osd-text-render sdr-dpi sdr-passband sdr-timing ssb-worker ssb-stream clar amc-mic-eq
dsp filter-timing filter-toggle cat-polling settings-channel-baud-ui callsign-baud encoder-osd
meter-diagnostics transmit-meter-poll transmit-meter-ai encoder-shortcut encoder-audio-health
encoder-spectrum-geometry encoder-spectrum-preservation cat-log proc vfo-swap-ai split-auto
radio-api-values tune-format tune-color-ui ssb-narrowband-settings ssb-seek-divider encoder-raw
encoder-settings alert-settings startup-sub-warning noise-warning cat-status frequency-entry
encoder-divider detector-buttons rx2-checks mode-swap-arbitration-ui local-api-routing-arbitration
frequency-arbitration-ui transmit-confirmation cat-scheduler encoder ssb-chart sdr pinned-ui
pinned-override encoder-modifiers ssb-layout sdr-settings dial log4om-click
remove-pinned-frequency
'@ -split '\s+' | Where-Object { $_ }
foreach ($selector in $headless) {
    $suffix = if ($selector.EndsWith('-checks')) { '' } else { '-only' }
    Run-Suite 'ConnectionTimeoutChecks' "--$selector$suffix"
}
$cat = @'
display-suspend tuner-ai cat-frequency-recovery cat-reconnect-lifecycle cat-transport omnirig-ptt
omnirig-unknown-policy omnirig-caller-arbitration omnirig-session-arbitration mode-swap-arbitration
routing-arbitration omnirig-sequence-arbitration frequency-arbitration radio-status-events
radio-state-events omnirig-com-diagnostics omnirig-feedback radio-session-bridge radio-startup-confirmation
radio-state-frames omnirig-sequence omnirig-mode omnirig-vfo tx-waterfall alert-reconnect
transmit-meter-ai status-panel
'@ -split '\s+' | Where-Object { $_ }
foreach ($selector in $cat) { Run-Suite 'CatSerialConnectionChecks' "--$selector-only" }
$nativeSelectors = @'
encoder-keyboard-native encoder-osd-corners encoder-osd-dual-frame encoder-osd-geometry
encoder-osd-interaction-native encoder-osd-lifecycle encoder-osd-mode-refresh encoder-osd-native
encoder-osd-race encoder-osd-resize encoder-osd-rf-coverage encoder-osd-smeter-render
encoder-shortcut-hold encoder-shortcut-hold-pump pin-osd-native-activation-flow pin-osd-native-focus
pin-osd-native-foreground-fallback sdrconnect-ui-fft ssb-acquisition-osd ssb-detections-native
ssb-osd-native ssb-seek-osd ssb-tooltip-native transmit-osd tuner-alert-osd window-lifetime-native
'@ -split '\s+' | Where-Object { $_ }
foreach ($selector in $nativeSelectors) {
    $name = "ConnectionTimeoutChecks --$selector-only (native UI)"
    Write-Host "SKIP $name"
    $results.Add([PSCustomObject]@{ Name = $name; Status = 'SKIP'; Seconds = 0 })
}
foreach ($skip in @('physical radio and RF', 'native UI and registered COM window activation',
        'ConnectionTimeoutChecks --cat-ai-hardware-only (physical radio)',
        'ConnectionTimeoutChecks --sdr-lifecycle-only (potentially shared SDRconnect process)',
        'COM probes requiring isolated registration')) {
    Write-Host "SKIP $skip"
    $results.Add([PSCustomObject]@{ Name = $skip; Status = 'SKIP'; Seconds = 0 })
}
$total.Stop()
Write-Host "`n=== Regression summary ==="
foreach ($result in $results) { Write-Host ("{0} {1} ({2:F1} s)" -f $result.Status, $result.Name, $result.Seconds) }
foreach ($status in @('PASS', 'FAIL', 'XFAIL', 'XPASS', 'SKIP', 'TIMEOUT')) {
    $count = @($results | Where-Object { $_.Status -eq $status }).Count
    if ($status -eq 'XFAIL') { Write-Host "XFAIL: $ssbXfail SSB cases" }
    elseif ($status -eq 'XPASS') { Write-Host "XPASS: $ssbXpass SSB cases" }
    else { Write-Host "${status}: $count suites" }
}
if ($null -ne $ssbSummary) { Write-Host "SSB cases: $ssbSummary" }
Write-Host ("Total time: {0:F1} s" -f $total.Elapsed.TotalSeconds)
if (@($results | Where-Object { $_.Status -in @('FAIL', 'TIMEOUT') }).Count -gt 0 -or
    $ssbXpass -gt 0) { exit 1 }
exit 0
