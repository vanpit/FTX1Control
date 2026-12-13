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

$processes = @()
function Start-Instance([string] $id) {
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $app
    $info.Arguments = "--single-instance-probe $id"
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.CreateNoWindow = $true
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $info
    if (-not $process.Start()) { throw 'Could not start instance probe.' }
    return $process
}
function Read-Line($process, [string] $expected) {
    $line = $process.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(30000)) { throw "Timed out waiting for PID $($process.Id)." }
    if ($line.Result -ne $expected) {
        if ($process.HasExited) { throw "Unexpected output '$($line.Result)': $($process.StandardError.ReadToEnd())" }
        throw "Unexpected output '$($line.Result)'; expected '$expected'."
    }
}
function Check-Exit($process) {
    if (-not $process.WaitForExit(30000)) { throw "PID $($process.Id) did not exit." }
    if ($process.ExitCode -ne 0) { throw "PID $($process.Id) failed: $($process.StandardError.ReadToEnd())" }
}
try {
    $id = [Guid]::NewGuid().ToString('N')
    $first = Start-Instance $id
    $processes += $first
    Read-Line $first 'PRIMARY'
    foreach ($attempt in 1..2) {
        $second = Start-Instance $id
        $processes += $second
        Read-Line $second 'SECONDARY'
        Check-Exit $second
        Read-Line $first 'ACTIVATED'
    }
    Stop-Process -Id $first.Id -Force
    if (-not $first.WaitForExit(30000)) { throw 'Crashed instance did not exit.' }
    $replacement = Start-Instance $id
    $processes += $replacement
    Read-Line $replacement 'PRIMARY'
    $second = Start-Instance $id
    $processes += $second
    Read-Line $second 'SECONDARY'
    Check-Exit $second
    Read-Line $replacement 'ACTIVATED'
    $replacement.StandardInput.WriteLine()
    Check-Exit $replacement

    $id = [Guid]::NewGuid().ToString('N')
    $simultaneous = @()
    foreach ($attempt in 1..6) {
        $process = Start-Instance $id
        $processes += $process
        $simultaneous += $process
    }
    $primary = $null
    foreach ($process in $simultaneous) {
        $line = $process.StandardOutput.ReadLineAsync()
        if (-not $line.Wait(30000)) { throw "Timed out waiting for PID $($process.Id)." }
        if ($line.Result -eq 'PRIMARY') {
            if ($null -ne $primary) { throw 'More than one primary instance started.' }
            $primary = $process
        } elseif ($line.Result -eq 'SECONDARY') {
            Check-Exit $process
        } else {
            throw "Unexpected instance result '$($line.Result)'."
        }
    }
    if ($null -eq $primary) { throw 'No primary instance started.' }
    Read-Line $primary 'ACTIVATED'
    $primary.StandardInput.WriteLine()
    Check-Exit $primary
    Write-Host 'Single-instance coordination passed in isolated application processes; no radio was connected.'
}
finally {
    foreach ($process in $processes) {
        if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
        $process.Dispose()
    }
}
