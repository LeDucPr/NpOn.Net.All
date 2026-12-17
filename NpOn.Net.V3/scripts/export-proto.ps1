[CmdletBinding()]
param(
    [string]$OutputDir = "artifacts/proto",
    [string]$Configuration = "Release",
    [switch]$UseFeedMode
)

$ErrorActionPreference = "Stop"

$v3Root = Split-Path -Parent $PSScriptRoot
$targetDir = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $v3Root $OutputDir }
$useLocalRefs = if ($UseFeedMode.IsPresent) { "false" } else { "true" }

Push-Location $v3Root
try {
    if (-not (Test-Path $targetDir)) {
        New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    }

    Write-Host "[export-proto] Running Code-First Proto3 schema export tests (UseLocalProjectReferences=$useLocalRefs)..." -ForegroundColor Cyan
    $archProj = Join-Path $v3Root "tests/NpOn.Architecture.Tests/NpOn.Architecture.Tests.csproj"
    & dotnet test $archProj -c $Configuration ("-p:UseLocalProjectReferences=" + $useLocalRefs) --filter "FullyQualifiedName~CodeFirst|FullyQualifiedName~Proto" --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "Code-First Proto3 export verification failed."
    }

    $candidateDirs = @(
        (Join-Path $v3Root "src/Gateways/NpOn.SSO/bin/$Configuration/net10.0/proto"),
        (Join-Path $v3Root "src/Services/Account/Service/NpOn.AccountService/bin/$Configuration/net10.0/proto"),
        (Join-Path $v3Root "src/Services/Tracker/Service/NpOn.TrackerService/bin/$Configuration/net10.0/proto")
    )

    foreach ($dir in $candidateDirs) {
        if (Test-Path $dir) {
            Copy-Item -Path (Join-Path $dir "*") -Destination $targetDir -Recurse -Force
        }
    }

    $protoFiles = @(Get-ChildItem -Path $targetDir -Recurse -Filter "*.proto" -ErrorAction SilentlyContinue)
    Write-Host "[export-proto] Export complete. Proto files in ${targetDir}: $($protoFiles.Count)" -ForegroundColor Green
}
finally {
    Pop-Location
}
