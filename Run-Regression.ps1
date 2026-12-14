$projects = @(
    'Tests\CatSerialConnectionChecks\CatSerialConnectionChecks.csproj'
    'Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj'
    'Tests\LocalApiChecks\LocalApiChecks.csproj'
    'Tests\SsbSignalDetectorChecks\SsbSignalDetectorChecks.csproj'
    'Tests\WindowsStartupChecks\WindowsStartupChecks.csproj'
    'Tests\UdpReceiverRetryChecks\UdpReceiverRetryChecks.csproj'
    'Tests\LocalApiViewModelChecks\LocalApiViewModelChecks.csproj'
    'Tests\Log4OmViewModelChecks\Log4OmViewModelChecks.csproj'
)

$results = @()
foreach ($project in $projects) {
    $name = Split-Path (Split-Path $project -Parent) -Leaf
    Write-Host "`n=== $name ==="
    try {
        $branch = & git -C $PSScriptRoot branch --show-current
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) {
            throw 'Cannot determine the current Git branch.'
        }
        Write-Host "Git branch: $branch"
        $global:LASTEXITCODE = 0
        & dotnet run --project (Join-Path $PSScriptRoot $project)
        $exitCode = $LASTEXITCODE
        if ($exitCode -eq 0 -and $name -eq 'ConnectionTimeoutChecks') {
            Write-Host "`n=== Radio readiness checks ==="
            $branch = & git -C $PSScriptRoot branch --show-current
            if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) {
                throw 'Cannot determine the current Git branch.'
            }
            & dotnet run --project (Join-Path $PSScriptRoot $project) --no-build -- --radio-readiness-only
            $exitCode = $LASTEXITCODE
        }
    }
    catch {
        Write-Host "Unable to run ${name}: $_"
        $exitCode = 1
    }
    $results += [PSCustomObject]@{ Suite = $name; ExitCode = $exitCode }
}

Write-Host "`n=== Regression summary ==="
foreach ($result in $results) {
    $status = if ($result.ExitCode -eq 0) { 'PASS' } else { 'FAIL' }
    Write-Host "$status $($result.Suite) (exit $($result.ExitCode))"
}
if (@($results | Where-Object { $_.ExitCode -ne 0 }).Count -gt 0) {
    exit 1
}
exit 0
