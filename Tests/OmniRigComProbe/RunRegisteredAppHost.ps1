param([switch] $Gui)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$branch = & git -C $root branch --show-current
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) { throw 'Active branch unavailable.' }
$configurationDirectory = if ($branch -eq 'main') { 'Debug' } else { ($branch -replace '/', '-') + '\Debug' }
$app = Join-Path $root "bin\$configurationDirectory\FTX1Control.exe"
$marker = Join-Path (Split-Path $app) '.ftx1-branch'
if (-not (Test-Path -LiteralPath $app -PathType Leaf) -or
    -not (Test-Path -LiteralPath $marker) -or (Get-Content -LiteralPath $marker -Raw).Trim() -ne $branch) {
    throw 'Application output does not match the active branch.'
}
$library = (Resolve-Path (Join-Path $root 'Interop\OmniRig-independent.tlb')).Path
& (Join-Path $PSScriptRoot 'RunAppHost.ps1') -IndependentTypeLibrary $library

$id = '7a8e4f31-' + [Guid]::NewGuid().ToString('D').Substring(9)
$clsid = '{' + $id.ToUpperInvariant() + '}'
$keyPath = "Software\Classes\CLSID\$clsid"
$token = [Guid]::NewGuid().ToString('N')
$settings = Join-Path $PSScriptRoot ("obj\Activation-$token")
$mode = if ($Gui) { '--omnirig-gui-probe' } else { '--omnirig-activation-probe' }
$arguments = '{0} "{1}" "{2}" {3}' -f $mode, $settings, $library, $id
$command = '"{0}" {1}' -f $app, $arguments
$views = @([Microsoft.Win32.RegistryView]::Registry32, [Microsoft.Win32.RegistryView]::Registry64)
$processes = @()
$registered = $false
$stop = $null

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
function Read-Line($process, [string] $expected) {
    $line = $process.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(60000)) { throw "Timed out waiting for PID $($process.Id)." }
    if ($line.Result -ne $expected) {
        if ($process.HasExited) { throw "Unexpected output '$($line.Result)': $($process.StandardError.ReadToEnd())" }
        throw "Unexpected output '$($line.Result)'; expected '$expected'."
    }
}
function Check-Exit($process, [string] $expectedText = '') {
    if (-not $process.WaitForExit(60000)) { throw "PID $($process.Id) did not exit." }
    $output = $process.StandardOutput.ReadToEnd()
    $errorText = $process.StandardError.ReadToEnd()
    if ($process.ExitCode -ne 0 -or ($expectedText -and -not $output.Contains($expectedText))) {
        throw "PID $($process.Id) failed ($($process.ExitCode)): $output $errorText"
    }
}
function Get-TestServers {
    @(Get-CimInstance Win32_Process -Filter "Name = 'FTX1Control.exe'" |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($id) })
}
function Stop-TestServer {
    $servers = @(Get-TestServers)
    if ($servers.Count -ne 1) { throw "Expected one test host; found $($servers.Count)." }
    $process = Get-Process -Id $servers[0].ProcessId
    $null = $process.Handle
    [void]$stop.Set()
    if (-not $process.WaitForExit(60000)) { throw "Test host PID $($process.Id) did not stop." }
    if ($process.ExitCode -ne 0) { throw "Test host PID $($process.Id) exited with $($process.ExitCode)." }
    $process.Dispose()
}

try {
    foreach ($hive in @([Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryHive]::LocalMachine)) {
        foreach ($view in $views) {
            $registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view)
            try {
                $existing = $registry.OpenSubKey($keyPath)
                if ($null -ne $existing) { $existing.Dispose(); throw "Test CLSID already exists in $hive $view." }
            } finally { $registry.Dispose() }
        }
    }
    New-Item -ItemType Directory -Path $settings | Out-Null
    $stop = New-Object System.Threading.EventWaitHandle($false, [System.Threading.EventResetMode]::ManualReset,
        "Local\FTX1Control-ComProbe-$($id.Replace('-', '')).stop")
    foreach ($view in $views) {
        $registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser, $view)
        try {
            $existing = $registry.OpenSubKey($keyPath)
            if ($null -ne $existing) {
                try {
                    if ($existing.GetValue('FTX1ControlIsolatedProbe') -ne $token) {
                        throw 'Another registration appeared for the test CLSID.'
                    }
                } finally { $existing.Dispose() }
                continue
            }
            $key = $registry.CreateSubKey($keyPath)
            try {
                $key.SetValue('FTX1ControlIsolatedProbe', $token)
                $registered = $true
                $server = $key.CreateSubKey('LocalServer32')
                try { $server.SetValue('', $command) } finally { $server.Dispose() }
            } finally { $key.Dispose() }
        } finally { $registry.Dispose() }
    }

    foreach ($architecture in @('x86', 'x64')) {
        $client = Start-Probe (Join-Path $PSScriptRoot "obj\GeneratedAppHostClient-$architecture.exe") "--class-id $id"
        $processes += $client
        Check-Exit $client "PASS generated client properties $architecture"
    }
    if ($Gui) {
        $serverInfo = @(Get-TestServers)
        if ($serverInfo.Count -ne 1) { throw 'Expected one GUI host after COM activation.' }
        $serverProcess = Get-Process -Id $serverInfo[0].ProcessId
        $visible = $false
        for ($attempt = 0; $attempt -lt 100; $attempt++) {
            $serverProcess.Refresh()
            if ($serverProcess.MainWindowHandle -ne [IntPtr]::Zero) { $visible = $true; break }
            Start-Sleep -Milliseconds 100
        }
        if (-not $visible) { throw 'The COM activation did not apply the default visible-window startup preference.' }
        $secondary = Start-Probe $app $arguments
        $processes += $secondary
        Check-Exit $secondary
        $visible = $false
        for ($attempt = 0; $attempt -lt 100; $attempt++) {
            $serverProcess.Refresh()
            if ($serverProcess.MainWindowHandle -ne [IntPtr]::Zero) { $visible = $true; break }
            Start-Sleep -Milliseconds 100
        }
        $serverProcess.Dispose()
        if (-not $visible -or @(Get-TestServers).Count -ne 1) {
            throw 'Normal startup did not reveal the existing embedded application.'
        }
    }
    Stop-TestServer

    if ($Gui) {
    [System.IO.File]::WriteAllText((Join-Path $settings 'omnirig.json'),
        '{"StartMinimized":true,"KeepInSystemTray":false}')
    [void]$stop.Reset()
    $normal = Start-Probe $app $arguments
    $processes += $normal
    Read-Line $normal 'READY isolated application COM host'
    Read-Line $normal 'WINDOW_HIDDEN'
    $hiddenClient = Start-Probe (Join-Path $PSScriptRoot 'obj\GeneratedAppHostClient-x86.exe') "--class-id $id"
    $processes += $hiddenClient
    Check-Exit $hiddenClient 'PASS generated client properties x86'
    $hiddenServerInfo = @(Get-TestServers)
    if ($hiddenServerInfo.Count -ne 1) { throw 'Expected one minimized test host.' }
    $hiddenServer = Get-Process -Id $hiddenServerInfo[0].ProcessId
    $hiddenServer.Refresh()
    if ($hiddenServer.MainWindowHandle -ne [IntPtr]::Zero) {
        throw 'A COM client activation changed the minimized host visibility.'
    }
    $hiddenServer.Dispose()
    $comSecondary = Start-Probe $app ($arguments + ' -Embedding')
    $processes += $comSecondary
    Check-Exit $comSecondary
    $hiddenServerInfo = @(Get-TestServers)
    if ($hiddenServerInfo.Count -ne 1) { throw 'Expected one minimized test host.' }
    $hiddenServer = Get-Process -Id $hiddenServerInfo[0].ProcessId
    $hiddenServer.Refresh()
    if ($hiddenServer.MainWindowHandle -ne [IntPtr]::Zero) {
        throw 'A secondary COM activation changed the minimized host visibility.'
    }
    $manualSecondary = Start-Probe $app $arguments
    $processes += $manualSecondary
    Check-Exit $manualSecondary
    $hiddenServer.Refresh()
    $visible = $false
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $hiddenServer.Refresh()
        if ($hiddenServer.MainWindowHandle -ne [IntPtr]::Zero) { $visible = $true; break }
        Start-Sleep -Milliseconds 100
    }
    $hiddenServer.Dispose()
    if (-not $visible) { throw 'A manual secondary launch did not restore the minimized host window.' }
    if (@(Get-TestServers).Count -ne 1) { throw 'A second test application instance started.' }
    $holder = Start-Probe (Join-Path $PSScriptRoot 'obj\AppHostClient-x86.exe') "--class-id $id"
    $processes += $holder
    Read-Line $holder 'READY app host x86'
    Stop-TestServer
    $holder.StandardInput.WriteLine('shutdown')
    Read-Line $holder 'PASS app host x86'
    Check-Exit $holder
    } else {
        Write-Host 'SKIP registered host window visibility and manual activation (requires -Gui).'
    }

    [void]$stop.Reset()
    $restart = Start-Probe (Join-Path $PSScriptRoot 'obj\GeneratedAppHostClient-x64.exe') "--class-id $id"
    $processes += $restart
    Check-Exit $restart 'PASS generated client properties x64'
    $servers = @(Get-TestServers)
    if ($servers.Count -ne 1) { throw "Expected one test host before crash; found $($servers.Count)." }
    $crashed = Get-Process -Id $servers[0].ProcessId
    Stop-Process -Id $crashed.Id -Force
    if (-not $crashed.WaitForExit(60000)) { throw 'Crashed test host did not exit.' }
    $crashed.Dispose()
    $afterCrash = Start-Probe (Join-Path $PSScriptRoot 'obj\GeneratedAppHostClient-x86.exe') "--class-id $id"
    $processes += $afterCrash
    Check-Exit $afterCrash 'PASS generated client properties x86'
    Stop-TestServer
    Write-Host 'Isolated registered COM activation and application coordination passed; no physical radio was connected.'
}
finally {
    foreach ($process in $processes) {
        if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
        $process.Dispose()
    }
    foreach ($server in @(Get-TestServers)) { Stop-Process -Id $server.ProcessId -Force }
    if ($null -ne $stop) { $stop.Dispose() }
    if ($registered) {
        foreach ($view in $views) {
            $registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser, $view)
            try {
                $key = $registry.OpenSubKey($keyPath)
                if ($null -eq $key) { continue }
                try {
                    $server = $key.OpenSubKey('LocalServer32')
                    try {
                        if ($key.GetValue('FTX1ControlIsolatedProbe') -ne $token -or
                            @($key.GetValueNames()).Count -ne 1 -or @($key.GetSubKeyNames()).Count -ne 1 -or
                            $null -eq $server -or $server.GetValue('') -ne $command -or
                            @($server.GetValueNames()).Count -ne 1 -or @($server.GetSubKeyNames()).Count -ne 0) {
                            throw "Test registration changed externally; refusing to remove $keyPath in $view."
                        }
                    } finally { if ($null -ne $server) { $server.Dispose() } }
                } finally { $key.Dispose() }
                $registry.DeleteSubKeyTree($keyPath)
            } finally { $registry.Dispose() }
        }
    }
    $settingsFile = Join-Path $settings 'omnirig.json'
    if (Test-Path -LiteralPath $settingsFile -PathType Leaf) { Remove-Item -LiteralPath $settingsFile -Force }
    if (Test-Path -LiteralPath $settings) { Remove-Item -LiteralPath $settings -Recurse -Force }
}
