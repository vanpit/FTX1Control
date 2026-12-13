param(
    [Parameter(Mandatory = $true)][string] $IndependentTypeLibrary,
    [switch] $RequireTypedTypeInfo
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$branch = & git -C $root branch --show-current
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) { throw 'Active branch unavailable.' }
$library = (Resolve-Path -LiteralPath $IndependentTypeLibrary).Path
$configurationDirectory = if ($branch -eq 'main') { 'Debug' } else { ($branch -replace '/', '-') + '\Debug' }
$app = Join-Path $root "bin\$configurationDirectory\FTX1Control.exe"
if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw "Application not found: $app" }
$marker = Join-Path (Split-Path $app) '.ftx1-branch'
if (-not (Test-Path -LiteralPath $marker) -or (Get-Content -LiteralPath $marker -Raw).Trim() -ne $branch) {
    throw 'Application output does not match the active branch.'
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
$settings = Join-Path $PSScriptRoot ('obj\AppHost-' + [Guid]::NewGuid().ToString('N'))
try {
    $locked = $mutex.WaitOne(0)
    if (-not $locked) { throw 'Another application COM probe is running.' }
    New-Item -ItemType Directory -Path $settings | Out-Null
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
    $currentBranch = & git -C $root branch --show-current
    if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) { throw 'Active branch changed before interop compilation.' }
    $generator = Join-Path $PSScriptRoot 'obj\GenerateInterop.exe'
    $interop = Join-Path $PSScriptRoot 'obj\OmniRigGenerated.dll'
    & $compiler /nologo /target:exe "/out:$generator" (Join-Path $PSScriptRoot 'GenerateInterop.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Type-library importer compilation failed.' }
    Push-Location (Join-Path $PSScriptRoot 'obj')
    try {
        & $generator $library $interop
        if ($LASTEXITCODE -ne 0) { throw 'Type-library import failed.' }
    } finally { Pop-Location }
    foreach ($architecture in @('x86', 'x64')) {
        $currentBranch = & git -C $root branch --show-current
        if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) { throw 'Active branch changed before client compilation.' }
        $client = Join-Path $PSScriptRoot "obj\AppHostClient-$architecture.exe"
        & $compiler /nologo /target:exe "/platform:$architecture" /reference:Microsoft.CSharp.dll "/out:$client" (Join-Path $PSScriptRoot 'AppHostClient.cs')
        if ($LASTEXITCODE -ne 0) { throw "$architecture client compilation failed." }
        $generated = Join-Path $PSScriptRoot "obj\GeneratedAppHostClient-$architecture.exe"
        & $compiler /nologo /target:exe "/platform:$architecture" "/reference:$interop" "/out:$generated" (Join-Path $PSScriptRoot 'GeneratedAppHostClient.cs')
        if ($LASTEXITCODE -ne 0) { throw "$architecture generated client compilation failed." }
        & $client --expect-unregistered
        if ($LASTEXITCODE -ne 0) { throw "$architecture test CLSID is active." }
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
    function Read-Line($process, [string] $expected) {
        $line = $process.StandardOutput.ReadLineAsync()
        if (-not $line.Wait(30000)) { throw "Timed out waiting for PID $($process.Id)." }
        if ($line.Result -ne $expected) {
            if ($process.HasExited) { throw "Unexpected output '$($line.Result)': $($process.StandardError.ReadToEnd())" }
            throw "Unexpected output '$($line.Result)' from PID $($process.Id); expected '$expected'."
        }
        Write-Host $line.Result
    }
    $server = Start-Probe $app ('--omnirig-isolated-test "{0}" "{1}"' -f $settings, $library)
    $processes += $server
    Read-Line $server 'READY isolated application COM host'
    foreach ($architecture in @('x86', 'x64')) {
        $generatedArgs = @()
        if ($RequireTypedTypeInfo) { $generatedArgs += '--require-type-info' }
        & (Join-Path $PSScriptRoot "obj\GeneratedAppHostClient-$architecture.exe") @generatedArgs
        if ($LASTEXITCODE -ne 0) { throw "$architecture generated client failed." }
    }
    $clients = @()
    foreach ($architecture in @('x86', 'x64')) {
        $client = Start-Probe (Join-Path $PSScriptRoot "obj\AppHostClient-$architecture.exe") ''
        $processes += $client
        $clients += $client
        Read-Line $client "READY app host $architecture"
    }
    for ($i = 0; $i -lt $clients.Count; $i++) {
        $clients[$i].StandardInput.WriteLine()
        $architecture = @('x86', 'x64')[$i]
        Read-Line $clients[$i] "PASS app host $architecture"
        if (-not $clients[$i].WaitForExit(30000) -or $clients[$i].ExitCode -ne 0) { throw "$architecture client failed." }
    }
    $server.StandardInput.WriteLine()
    if (-not $server.WaitForExit(30000)) { throw 'Application host shutdown timed out.' }
    if ($server.ExitCode -ne 0) {
        throw "Application host did not shut down cleanly: $($server.StandardError.ReadToEnd())"
    }
    $server = Start-Probe $app ('--omnirig-isolated-test "{0}" "{1}"' -f $settings, $library)
    $processes += $server
    Read-Line $server 'READY isolated application COM host'
    $clients = @()
    foreach ($architecture in @('x86', 'x64')) {
        $client = Start-Probe (Join-Path $PSScriptRoot "obj\AppHostClient-$architecture.exe") ''
        $processes += $client
        $clients += $client
        Read-Line $client "READY app host $architecture"
    }
    $server.StandardInput.WriteLine()
    if (-not $server.WaitForExit(30000)) { throw 'Application host shutdown with active clients timed out.' }
    if ($server.ExitCode -ne 0) { throw "Application host shutdown failed: $($server.StandardError.ReadToEnd())" }
    for ($i = 0; $i -lt $clients.Count; $i++) {
        $clients[$i].StandardInput.WriteLine('shutdown')
        $architecture = @('x86', 'x64')[$i]
        Read-Line $clients[$i] "PASS app host $architecture"
        if (-not $clients[$i].WaitForExit(30000) -or $clients[$i].ExitCode -ne 0) { throw "$architecture client failed." }
    }
    $server = Start-Probe $app ('--omnirig-isolated-test "{0}" "{1}"' -f $settings, $library)
    $processes += $server
    Read-Line $server 'READY isolated application COM host'
    $server.StandardInput.WriteLine()
    if (-not $server.WaitForExit(30000)) { throw 'Restarted application host did not stop.' }
    if ($server.ExitCode -ne 0) { throw "Restarted application host failed: $($server.StandardError.ReadToEnd())" }
    foreach ($architecture in @('x86', 'x64')) {
        & (Join-Path $PSScriptRoot "obj\AppHostClient-$architecture.exe") --expect-unregistered
        if ($LASTEXITCODE -ne 0) { throw "$architecture test CLSID remained active." }
    }
    Write-Host 'Application COM property and lifecycle probe passed; typed type-info results are reported separately. No physical radio was connected.'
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
