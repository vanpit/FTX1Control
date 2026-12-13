param(
    [Parameter(Mandatory = $true)]
    [string] $ReferenceTypeLibrary
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$branch = & git -C $root branch --show-current
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($branch)) {
    throw 'Unable to determine the active Git branch.'
}
Write-Host "Active branch: $branch"

$reference = (Resolve-Path -LiteralPath $ReferenceTypeLibrary).Path
$midl = (Get-Command midl.exe -ErrorAction Stop).Source
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw "C# compiler not found: $compiler"
}
$output = Join-Path $PSScriptRoot 'obj\IndependentTypeLibrary'
$mutex = New-Object System.Threading.Mutex($false, 'Local\FTX1Control-OmniRigTypeLibraryCheck')
$locked = $false
try {
    $locked = $mutex.WaitOne(0)
    if (-not $locked) { throw 'Another independent type-library check is running.' }
    New-Item -ItemType Directory -Force -Path $output | Out-Null
    & $midl /nologo /env win32 /out $output /tlb OmniRig-independent.tlb (Join-Path $root 'Interop\OmniRig.idl')
    if ($LASTEXITCODE -ne 0) { throw 'Independent type-library compilation failed.' }
    $candidate = Join-Path $output 'OmniRig-independent.tlb'
    foreach ($architecture in @('x86', 'x64')) {
        $inspector = Join-Path $output "CompareTypeLibraries-$architecture.exe"
        & $compiler /nologo /target:exe "/platform:$architecture" "/out:$inspector" (Join-Path $PSScriptRoot 'CompareTypeLibraries.cs')
        if ($LASTEXITCODE -ne 0) { throw "$architecture inspector compilation failed." }
        & $inspector --interop $reference $candidate
        if ($LASTEXITCODE -ne 0) { throw "$architecture type-library comparison failed." }
        & $inspector --interop $candidate (Join-Path $root 'Interop\OmniRig-independent.tlb')
        if ($LASTEXITCODE -ne 0) { throw "$architecture packaged type library differs from the generated IDL." }
    }

    $currentBranch = & git -C $root branch --show-current
    if ($LASTEXITCODE -ne 0 -or $currentBranch -ne $branch) {
        throw 'The active branch changed before building the contract checks.'
    }
    & dotnet run --project (Join-Path $root 'Tests\OmniRigChecks\OmniRigChecks.csproj') --no-restore -p:Platform=AnyCPU -- --independent-tlb $candidate
    if ($LASTEXITCODE -ne 0) { throw 'Independent type library failed the managed contract checks.' }
    & (Join-Path $PSScriptRoot 'Run.ps1') -IndependentTypeLibrary $candidate
    if ($LASTEXITCODE -ne 0) { throw 'Independent type library failed the cross-process COM checks.' }
}
finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
