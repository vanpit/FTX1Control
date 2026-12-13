$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$branch = & git -C $root branch --show-current
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) { throw 'Active branch unavailable.' }
$configuration = if ($branch -eq 'main') { 'Debug' } else { ($branch -replace '/', '-') + '\Debug' }
$directory = Join-Path $root "bin\$configuration"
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
    $server = Start-Probe $app ('--omnirig-cat-probe "{0}" "{1}"' -f $settings, $library)
    $processes += $server
    Expect-Line $server 'READY isolated application COM host'
    Send-Line $server 'FRAME RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;' 'OK FRAME'
    $clients = @()
    foreach ($architecture in @('x86', 'x64')) {
        $client = Start-Probe (Join-Path $work "SimulatedClient-$architecture.exe") ''
        $processes += $client
        $clients += $client
        Expect-Line $client "READY simulated client $architecture"
    }
    Send-Line $server 'FRAME FA014100000;' 'OK FRAME'
    foreach ($client in $clients) { Send-Line $client 'CHECK' 'PASS AI and reads' }
    Send-Line $server 'WRITES' 'WRITES '
    Send-Line $clients[0] 'WRITE' 'PASS write pending'
    Send-Line $server 'WRITES' 'WRITES FA014150000;'
    Send-Line $server 'FRAME FA014150000;' 'OK FRAME'
    foreach ($client in $clients) { Send-Line $client 'CONFIRMED' 'PASS write confirmed' }
    Send-Line $server 'DISCONNECT' 'OK DISCONNECT'
    foreach ($client in $clients) { Send-Line $client 'OFFLINE' 'PASS disconnect' }
    Send-Line $server 'CONNECT' 'OK CONNECT'
    foreach ($client in $clients) { Send-Line $client 'ONLINE' 'PASS reconnect' }
    foreach ($client in $clients) {
        Send-Line $client 'STOP' 'PASS simulated client'
        if (-not $client.WaitForExit(30000) -or $client.ExitCode -ne 0) { throw 'A client did not exit cleanly.' }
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
    if (Test-Path -LiteralPath $settings) { Remove-Item -LiteralPath $settings -Force }
    foreach ($name in @('GenerateInterop.exe', 'OmniRigGenerated.dll', 'OmniRig-independent.tlb',
            'SimulatedClient-x86.exe', 'SimulatedClient-x64.exe', 'Check-x86.exe', 'Check-x64.exe')) {
        $path = Join-Path $work $name
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Force }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
