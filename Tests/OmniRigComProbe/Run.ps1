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
foreach ($architecture in @('x86', 'x64')) {
    $executable = Join-Path $output "OmniRigProbe-$architecture.exe"
    & $compiler /nologo /target:exe "/platform:$architecture" "/out:$executable" $source
    if ($LASTEXITCODE -ne 0) { throw "$architecture probe compilation failed." }
    & $executable --expect-unregistered
    if ($LASTEXITCODE -ne 0) { throw "$architecture COM activation probe failed." }
}
