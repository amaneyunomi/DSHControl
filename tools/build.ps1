param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\DshControl\DshControl.csproj'
$tests = Join-Path $root 'tests\DshControl.Smoke\DshControl.Smoke.csproj'

if (-not $SkipTests) {
    dotnet run --project $tests -c Debug
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

# Small single-file build: requires the .NET 10 Desktop Runtime on the target machine.
dotnet publish $project -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
    -o (Join-Path $root 'publish')
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

# Portable build: includes the runtime; ship the whole publish-standalone folder.
dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false `
    -o (Join-Path $root 'publish-standalone')
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host ""
Write-Host "Build complete:"
Write-Host "  $(Join-Path $root 'publish\DshControl.exe')"
Write-Host "  $(Join-Path $root 'publish-standalone\DshControl.exe')"
